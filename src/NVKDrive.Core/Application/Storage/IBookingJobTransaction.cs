using NVKDrive.Application.Bookings;
using NVKDrive.Application.Tools;
using NVKDrive.Domain.Bookings;

namespace NVKDrive.Application.Storage;

public interface IBookingJobTransaction : IToolTransaction
{
    /// <summary>Commits staged changes, the job transition, its result and its response together.</summary>
    ToolError? CommitBooking(
        Guid jobId, Func<BookingJob, ToolError?> transition,
        BookingResult result, IBookingJobResponseFactory responses);
}
