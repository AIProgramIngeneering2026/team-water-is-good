using NVKDrive.Application.Dispatching;
using NVKDrive.Application.Storage;
using NVKDrive.Application.Tools;
using NVKDrive.Domain.Bookings;

namespace NVKDrive.Application.Bookings;

public sealed class BookingJobOperations(IBookingJobStore store, Dispatcher dispatcher) : IBookingJobOperations
{
    public const string CreateOperation = "CREATE_BOOKING";

    public async Task<CreateBookingJobOutcome> CreateAsync(
        Guid userId, Guid key, CreateBookingJobCommand command, CancellationToken cancellationToken)
    {
        var binding = await store.RegisterAsync(userId, key, command, cancellationToken);
        if (binding.Command != command)
            return new CreateBookingJobOutcome.KeyReused();
        if (binding.Response is { } existing)
            return new CreateBookingJobOutcome.Finished(existing);

        var result = await dispatcher.DispatchBookingAsync<BookingCommand, BookingResult>(
            CreateOperation, binding.JobId,
            new BookingCommand(BookingOperation.Create, command.TripId, null, command.SeatCount, command.BookingForOthers),
            userId, cancellationToken);

        var current = await store.FindRequestAsync(userId, key, cancellationToken);
        if (current?.Response is { } response)
            return new CreateBookingJobOutcome.Finished(response);

        if (result is ToolResult<BookingResult>.Failure { Error.Code: "JOB_ALREADY_PROCESSING" })
            return new CreateBookingJobOutcome.InProgress(binding.JobId);

        throw new InvalidOperationException("Booking processing ended without a stored response.");
    }

    public async Task<BookingJobView?> FindAsync(Guid userId, Guid jobId, CancellationToken cancellationToken)
    {
        var job = await store.FindOwnedAsync(userId, jobId, cancellationToken);
        if (job?.Status != BookingJobStatus.Processing)
            return job;

        await dispatcher.ExpireBookingJobAsync(jobId, cancellationToken);
        return await store.FindOwnedAsync(userId, jobId, cancellationToken);
    }
}
