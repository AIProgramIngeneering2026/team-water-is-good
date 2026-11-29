using NVKDrive.Application.Bookings;
using NVKDrive.Application.Tools;

namespace NVKDrive.Application.Storage;

public interface IBookingJobStore : ICoreStore
{
    /// <summary>Atomically creates the job and reserves the key, or returns the current binding.</summary>
    Task<BookingJobRegistration> RegisterAsync(
        Guid userId, Guid key, CreateBookingJobCommand command, CancellationToken cancellationToken);

    Task<BookingJobView?> FindOwnedAsync(Guid userId, Guid jobId, CancellationToken cancellationToken);

    /// <summary>Includes the immutable response snapshot after finalization.</summary>
    Task<BookingJobRegistration?> FindRequestAsync(
        Guid userId, Guid key, CancellationToken cancellationToken);

    /// <summary>Applies a terminal failure under a job lock and stores its response atomically.</summary>
    Task<ToolError?> FinalizeFailureAsync(
        Guid jobId, Func<Domain.Bookings.BookingJob, ToolError?> transition,
        IBookingJobResponseFactory responses, CancellationToken cancellationToken);
}

public sealed record BookingJobRegistration(
    Guid JobId, CreateBookingJobCommand Command, BookingJobResponse? Response);
