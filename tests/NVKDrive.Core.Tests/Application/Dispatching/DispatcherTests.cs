using Microsoft.Extensions.Logging;
using NVKDrive.Application.Bookings;
using NVKDrive.Application.Dispatching;
using NVKDrive.Application.Tools;
using NVKDrive.Domain.Bookings;
using NVKDrive.Domain.Trips;
using NVKDrive.Infrastructure.Storage;

namespace NVKDrive.Core.Tests.Application.Dispatching;

public sealed class DispatcherTests
{
    private const string Operation = "example";
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(1);
    private readonly TestClock clock = new();
    private readonly Guid jobId = Guid.NewGuid();
    private readonly Guid tripId = Guid.NewGuid();
    private readonly Guid passengerId = Guid.NewGuid();
    private readonly ToolRegistry registry = new();
    private readonly InMemoryCoreStore store;
    private readonly Dispatcher dispatcher;
    private readonly EventLogger logger = new();

    public DispatcherTests()
    {
        var trip = new Trip(tripId, Guid.NewGuid(), 2, null, null);
        store = new InMemoryCoreStore([trip], [new BookingJob(jobId)]);
        dispatcher = new Dispatcher(registry, store, clock, LeaseDuration, logger: logger);
    }

    [Fact]
    public async Task test_dispatch_unknown_operation_leaves_job_created()
    {
        var result = await DispatchBookingAsync();

        Assert.Equal("UNKNOWN_OPERATION", ErrorOf(result).Code);
        Assert.Equal(BookingJobStatus.Created, dispatcher.GetJob(jobId)?.Status);
    }

    [Fact]
    public async Task test_dispatch_registered_tool_without_job_returns_result()
    {
        registry.Register<string, string>(Operation, _ => new TestTool((command, context, _) =>
        {
            Assert.Null(context.JobId);
            Assert.Null(context.LeaseToken);
            Assert.Null(context.UserId);
            Assert.NotEqual(Guid.Empty, context.OperationId);
            return Task.FromResult<ToolResult<string>>(new ToolResult<string>.Success(command));
        }));

        var result = await dispatcher.DispatchAsync<string, string>(Operation, tripId, "command");

        Assert.Equal("command", Assert.IsType<ToolResult<string>.Success>(result).Value);
        Assert.Equal(BookingJobStatus.Created, dispatcher.GetJob(jobId)?.Status);
    }

    [Fact]
    public async Task test_dispatch_concurrent_requests_invokes_tool_once()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        registry.Register<string, string>(Operation, _ => new TestTool(async (_, _, cancellationToken) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await finish.Task.WaitAsync(cancellationToken);
            return new ToolResult<string>.Success("done");
        }));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = DispatchBookingAsync(timeout.Token);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            Assert.Equal(BookingJobStatus.Processing, dispatcher.GetJob(jobId)?.Status);
            var duplicate = await DispatchBookingAsync(timeout.Token);
            Assert.Equal("JOB_ALREADY_PROCESSING", ErrorOf(duplicate).Code);
        }
        finally
        {
            finish.TrySetResult();
        }

        Assert.IsType<ToolResult<string>.Success>(await first);
        Assert.Equal(1, calls);
        Assert.Equal(new[] { 7101, 7102 }, logger.Events.Select(e => e.Id));
        Assert.Equal(BookingJobStatus.Confirmed, dispatcher.GetJob(jobId)?.Status);
    }

    [Fact]
    public async Task test_dispatch_when_tool_throws_fails_job_and_discards_writes()
    {
        var bookingId = Guid.NewGuid();
        RegisterStagingTool(bookingId, () => throw new InvalidOperationException("private details"));

        var result = await DispatchBookingAsync();

        var error = ErrorOf(result);
        Assert.Equal("TOOL_EXECUTION_FAILED", error.Code);
        Assert.DoesNotContain("private details", error.Message);
        Assert.Equal(BookingJobStatus.Failed, dispatcher.GetJob(jobId)?.Status);
        Assert.Equal(new BookingJobError(error.Code, error.Message, error.Field), dispatcher.GetJob(jobId)?.Error);
        await AssertNoBookingAsync(bookingId);
    }

    [Fact]
    public async Task test_dispatch_when_lease_expires_discards_writes()
    {
        var bookingId = Guid.NewGuid();
        RegisterStagingTool(bookingId, () => clock.Advance(LeaseDuration));

        var result = await DispatchBookingAsync();

        Assert.Equal("JOB_LEASE_EXPIRED", ErrorOf(result).Code);
        Assert.Equal(BookingJobStatus.Failed, store.FindJob(jobId)?.Status);
        Assert.Equal("PROCESSING_INTERRUPTED", store.FindJob(jobId)?.Error?.Code);
        await AssertNoBookingAsync(bookingId);
    }

    [Fact]
    public async Task test_dispatch_when_cancelled_discards_writes()
    {
        using var cancellation = new CancellationTokenSource();
        var bookingId = Guid.NewGuid();
        RegisterStagingTool(bookingId, cancellation.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DispatchBookingAsync(cancellation.Token));
        Assert.Equal(new[] { 7101, 7102 }, logger.Events.Select(e => e.Id));
        Assert.Contains("EXECUTION_CANCELED", logger.Events.Last().Message);

        await AssertNoBookingAsync(bookingId);
        Assert.Equal(BookingJobStatus.Processing, dispatcher.GetJob(jobId)?.Status);
        clock.Advance(LeaseDuration);
        Assert.Equal(BookingJobStatus.Processing, dispatcher.GetJob(jobId)?.Status);
        Assert.Null(dispatcher.ExpireJob(jobId));
        Assert.Equal(BookingJobStatus.Failed, dispatcher.GetJob(jobId)?.Status);
        Assert.Equal("PROCESSING_INTERRUPTED", dispatcher.GetJob(jobId)?.Error?.Code);
    }

    [Fact]
    public async Task test_dispatch_when_another_trip_is_busy_runs_independently()
    {
        registry.Register<BookingCommand, BookingResult>("booking", session => new BookingTool(session));
        await using var otherSession = await store.BeginAsync(Guid.NewGuid(), CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var result = await dispatcher.DispatchBookingAsync<BookingCommand, BookingResult>(
            "booking", jobId, new(BookingOperation.Create, tripId, null, 1, false), passengerId, timeout.Token);

        Assert.IsType<ToolResult<BookingResult>.Success>(result);
        Assert.Equal(BookingJobStatus.Confirmed, dispatcher.GetJob(jobId)?.Status);
    }

    [Fact]
    public async Task test_dispatch_when_tool_stages_conflicting_job_preserves_success()
    {
        var bookingId = Guid.NewGuid();
        registry.Register<string, string>(Operation, session => new TestTool((_, context, _) =>
        {
            var job = session.FindJob(jobId)!;
            var error = job.Fail(context.LeaseToken!, clock.GetUtcNow(), new BookingJobError("TEST", "Staged error"));
            if (error is not null)
                throw new InvalidOperationException(error.Message);

            session.Save(job);
            session.Save(new Booking(bookingId, tripId, jobId, passengerId, 1));
            return Task.FromResult<ToolResult<string>>(new ToolResult<string>.Success("done"));
        }));

        Assert.IsType<ToolResult<string>.Success>(await DispatchBookingAsync());
        Assert.Equal(BookingJobStatus.Confirmed, dispatcher.GetJob(jobId)?.Status);
        Assert.Equal(jobId, store.FindBooking(bookingId)?.JobId);
    }

    private Task<ToolResult<string>> DispatchBookingAsync(CancellationToken cancellationToken = default)
    {
        return dispatcher.DispatchBookingAsync<string, string>(
            Operation, tripId, jobId, "command", passengerId, cancellationToken);
    }

    private void RegisterStagingTool(Guid bookingId, Action afterStage)
    {
        registry.Register<string, string>(Operation, session => new TestTool((_, _, _) =>
        {
            var trip = session.FindTrip(tripId)!;
            session.Save(trip with { RemainingSeats = trip.RemainingSeats - 1 });
            session.Save(new Booking(bookingId, tripId, jobId, passengerId, 1));
            afterStage();
            return Task.FromResult<ToolResult<string>>(new ToolResult<string>.Success("done"));
        }));
    }

    private async Task AssertNoBookingAsync(Guid bookingId)
    {
        await using var session = await store.BeginAsync(tripId, CancellationToken.None);
        Assert.Null(session.FindBooking(bookingId));
        Assert.Equal(2, session.FindTrip(tripId)?.RemainingSeats);
    }

    private static ToolError ErrorOf(ToolResult<string> result)
    {
        return Assert.IsType<ToolResult<string>.Failure>(result).Error;
    }

    private sealed class EventLogger : ILogger<Dispatcher>
    {
        public List<(int Id, string Message)> Events { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Events.Add((eventId.Id, formatter(state, exception)));
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            return now;
        }

        public void Advance(TimeSpan amount)
        {
            now += amount;
        }
    }

    private sealed class TestTool(
        Func<string, ToolContext, CancellationToken, Task<ToolResult<string>>> execute) : ITool<string, string>
    {
        public Task<ToolResult<string>> ExecuteAsync(
            string command, ToolContext context, CancellationToken cancellationToken)
        {
            return execute(command, context, cancellationToken);
        }
    }
}
