using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NVKDrive.Application.Bookings;
using NVKDrive.Application.Storage;
using NVKDrive.Application.Tools;
using NVKDrive.Application.Trips;
using NVKDrive.Domain.Bookings;

namespace NVKDrive.Application.Dispatching;

public sealed class Dispatcher(
    ToolRegistry registry,
    ICoreStore store,
    TimeProvider timeProvider,
    TimeSpan leaseDuration,
    IBookingJobResponseFactory? responses = null,
    ILogger<Dispatcher>? logger = null)
{
    private readonly ILogger<Dispatcher> events = logger ?? NullLogger<Dispatcher>.Instance;
    private readonly Guid workerId = Guid.NewGuid();
    private readonly TimeSpan leaseDuration = ValidateDuration(leaseDuration);

    public BookingJob? GetJob(Guid jobId) => store.FindJob(jobId);

    public ToolError? ExpireJob(Guid jobId) =>
        store.UpdateJob(jobId, job => job.ExpireLease(timeProvider.GetUtcNow()).ToToolError());

    public async Task ExpireBookingJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (GetJob(jobId)?.Lease is not { } lease || lease.ExpiresAt > timeProvider.GetUtcNow())
            return;

        if (store is IBookingJobStore bookingStore && responses is not null)
            await bookingStore.FinalizeFailureAsync(jobId,
                job => job.ExpireLease(timeProvider.GetUtcNow()).ToToolError(), responses, cancellationToken);
        else
            ExpireJob(jobId);
    }

    public Task<ToolResult<TResult>> DispatchAsync<TCommand, TResult>(
        string operation, TCommand command, Guid? userId = null, CancellationToken cancellationToken = default) =>
        DispatchCoreAsync<TCommand, TResult>(operation, null, null, command, userId, cancellationToken);

    public Task<ToolResult<TResult>> DispatchBookingAsync<TCommand, TResult>(
        string operation, Guid jobId, TCommand command, Guid? userId,
        CancellationToken cancellationToken = default) =>
        DispatchCoreAsync<TCommand, TResult>(operation, null, jobId, command, userId, cancellationToken);

    public Task<ToolResult<TResult>> DispatchAsync<TCommand, TResult>(
        string operation,
        Guid tripId,
        TCommand command,
        Guid? userId = null,
        CancellationToken cancellationToken = default)
    {
        return DispatchCoreAsync<TCommand, TResult>(
            operation, tripId, null, command, userId, cancellationToken);
    }

    public Task<ToolResult<TResult>> DispatchBookingAsync<TCommand, TResult>(
        string operation,
        Guid tripId,
        Guid jobId,
        TCommand command,
        Guid? userId,
        CancellationToken cancellationToken = default)
    {
        return DispatchCoreAsync<TCommand, TResult>(
            operation, tripId, jobId, command, userId, cancellationToken);
    }

    private async Task<ToolResult<TResult>> DispatchCoreAsync<TCommand, TResult>(
        string operation,
        Guid? suppliedTripId,
        Guid? jobId,
        TCommand command,
        Guid? userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var registration = registry.Resolve<TCommand, TResult>(operation);
        if (registration is ToolResult<Func<IToolSession, ITool<TCommand, TResult>>>.Failure unknown)
            return new ToolResult<TResult>.Failure(unknown.Error);

        var factory = ((ToolResult<Func<IToolSession, ITool<TCommand, TResult>>>.Success)registration).Value;
        var routeError = ResolveTrip(command, jobId.HasValue, suppliedTripId, out var tripId);
        if (routeError is not null)
            return routeError.ToFailure<TResult>();

        var leaseToken = jobId.HasValue ? Guid.NewGuid().ToString("N") : null;
        if (jobId is Guid id)
        {
            await ExpireBookingJobAsync(id, cancellationToken);
            var startError = store.UpdateJob(id, job =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var now = timeProvider.GetUtcNow();
                return job.Start(new JobLease(workerId, leaseToken!, now + leaseDuration), now).ToToolError();
            });
            if (startError is not null)
            {
                if (startError.Code == "JOB_LEASE_EXPIRED")
                    await ExpireBookingJobAsync(id, cancellationToken);
                return new ToolResult<TResult>.Failure(startError);
            }
        }

        if (jobId is not Guid executionId)
            return await ExecuteAsync(factory, command, userId, tripId, jobId, leaseToken, cancellationToken);

        events.LogInformation(new EventId(7101, "BookingJobStarted"),
            "BookingJobStarted {job_id} {operation} {outcome}", executionId, operation, "Started");
        try
        {
            var result = await ExecuteAsync(factory, command, userId, tripId, jobId, leaseToken, cancellationToken);
            if (result is ToolResult<TResult>.Failure failure)
                LogFailure(executionId, operation, failure.Error.Code,
                    failure.Error.Code == "TOOL_EXECUTION_FAILED" ? "Interrupted" : "Failed");
            else
                events.LogInformation(new EventId(7102, "BookingJobCompleted"),
                    "BookingJobCompleted {job_id} {operation} {outcome}", executionId, operation, "Confirmed");

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogFailure(executionId, operation, "EXECUTION_CANCELED", "Interrupted");
            throw;
        }
        catch (Exception)
        {
            LogFailure(executionId, operation, "EXECUTION_INTERRUPTED", "Interrupted");
            throw;
        }
    }

    private void LogFailure(Guid jobId, string operation, string code, string outcome) =>
        events.LogWarning(new EventId(7102, "BookingJobCompleted"),
            "BookingJobCompleted {job_id} {operation} {outcome} {error_code}", jobId, operation, outcome, code);

    private async Task<ToolResult<TResult>> ExecuteAsync<TCommand, TResult>(
        Func<IToolSession, ITool<TCommand, TResult>> factory,
        TCommand command,
        Guid? userId,
        Guid tripId,
        Guid? jobId,
        string? leaseToken,
        CancellationToken cancellationToken)
    {
        var context = new ToolContext(Guid.NewGuid(), userId, jobId, leaseToken);
        ToolResult<TResult> result;
        ToolError? writeError;
        await using (var session = await store.BeginAsync(tripId, cancellationToken))
        {

            // A trip session can wait behind an earlier operation on the same trip.
            // Check the lease again before invoking Tool.
            cancellationToken.ThrowIfCancellationRequested();
            if (jobId is Guid claimedId)
            {
                await ExpireBookingJobAsync(claimedId, cancellationToken);
                if (GetJob(claimedId)?.Lease?.Token != leaseToken)
                    return ToolErrorExtensions.ExpiredLease().ToFailure<TResult>();
            }

            cancellationToken.ThrowIfCancellationRequested();
            result = await ExecuteToolAsync(factory, session, command, context, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (jobId is not Guid finalId)
                writeError = result is ToolResult<TResult>.Success ? session.Commit() : null;
            else if (result is ToolResult<TResult>.Failure failure)
            {
                ToolError? Fail(BookingJob job) =>
                    job.Fail(leaseToken!, timeProvider.GetUtcNow(), failure.Error.ToBookingJobError()).ToToolError();

                if (store is IBookingJobStore bookingStore && responses is not null)
                {
                    if (failure.Error.Code == "TOOL_EXECUTION_FAILED")
                        return result;

                    writeError = await bookingStore.FinalizeFailureAsync(finalId, Fail, responses, cancellationToken);
                }
                else
                    writeError = store.UpdateJob(finalId, Fail);
            }
            else
            {
                ToolError? Confirm(BookingJob job) =>
                    job.Confirm(leaseToken!, timeProvider.GetUtcNow()).ToToolError();

                writeError = session is IBookingJobTransaction bookingSession && responses is not null
                    && result is ToolResult<TResult>.Success { Value: BookingResult bookingResult }
                    ? bookingSession.CommitBooking(finalId, Confirm, bookingResult, responses)
                    : session.Commit(finalId, Confirm);
            }
        }

        if (writeError is null) return result;

        if (jobId is Guid pendingId && writeError.Code == "JOB_LEASE_EXPIRED")
            await ExpireBookingJobAsync(pendingId, cancellationToken);

        return new ToolResult<TResult>.Failure(writeError);
    }

    private static async Task<ToolResult<TResult>> ExecuteToolAsync<TCommand, TResult>(
        Func<IToolSession, ITool<TCommand, TResult>> factory,
        IToolSession session,
        TCommand command,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await factory(session).ExecuteAsync(command, context, cancellationToken);
            return result is ToolResult<TResult>.Success or ToolResult<TResult>.Failure
                ? result
                : ToolErrorExtensions.ExecutionFailed().ToFailure<TResult>();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ToolErrorExtensions.ExecutionFailed().ToFailure<TResult>();
        }
    }

    private ToolError? ResolveTrip<TCommand>(TCommand command, bool claimsJob, Guid? suppliedTripId, out Guid tripId)
    {
        tripId = suppliedTripId.GetValueOrDefault();
        switch (command)
        {
            case BookingCommand booking:
                if (!Enum.IsDefined(booking.Operation))
                    return ToolErrorExtensions.InvalidParameter("operation", "Unknown booking operation");

                var isCreate = booking.Operation == BookingOperation.Create;
                if (claimsJob != isCreate)
                    return ToolErrorExtensions.InvalidParameter("operation", "Only booking creation must claim a job");

                if (isCreate)
                {
                    tripId = booking.TripId;
                    break;
                }

                if (booking.BookingId is not Guid bookingId || bookingId == Guid.Empty)
                    return ToolErrorExtensions.InvalidParameter("bookingId", "A booking identifier is required");

                var existingBooking = store.FindBooking(bookingId);
                if (existingBooking is null)
                    return new ToolError("BOOKING_NOT_FOUND", "The booking does not exist", "bookingId");

                tripId = existingBooking.TripId;
                break;

            case TripCompletionCommand completion:
                if (claimsJob)
                    return ToolErrorExtensions.InvalidParameter("operation", "Trip completion cannot claim a job");

                tripId = completion.TripId;
                break;

            default:
                if (suppliedTripId is null)
                    return ToolErrorExtensions.InvalidParameter("tripId", "A trip identifier is required");
                break;
        }

        if (suppliedTripId is Guid suppliedId && suppliedId != Guid.Empty && suppliedId != tripId)
            return ToolErrorExtensions.InvalidParameter("tripId", "The trip identifier does not match the command");

        return null;
    }

    private static TimeSpan ValidateDuration(TimeSpan duration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        return duration;
    }
}
