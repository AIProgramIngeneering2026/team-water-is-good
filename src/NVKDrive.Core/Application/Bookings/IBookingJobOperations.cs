namespace NVKDrive.Application.Bookings;

/// <summary>Booking job operations for an authenticated caller.</summary>
public interface IBookingJobOperations
{
    Task<CreateBookingJobOutcome> CreateAsync(
        Guid userId, Guid key, CreateBookingJobCommand command, CancellationToken cancellationToken);

    /// <summary>Returns null for both missing jobs and jobs owned by another user.</summary>
    Task<BookingJobView?> FindAsync(Guid userId, Guid jobId, CancellationToken cancellationToken);
}

public sealed record CreateBookingJobCommand(Guid TripId, int SeatCount, bool BookingForOthers);

public abstract record CreateBookingJobOutcome
{
    public sealed record Finished(BookingJobResponse Response) : CreateBookingJobOutcome;
    public sealed record InProgress(Guid JobId) : CreateBookingJobOutcome;
    public sealed record KeyReused : CreateBookingJobOutcome;
}
