using NVKDrive.Domain.Bookings;

namespace NVKDrive.Application.Bookings;

public sealed record BookingJobView(
    Guid Id,
    BookingJobStatus Status,
    BookingResult? Result,
    BookingJobError? Error);

/// <summary>Serialized response stored at job finalization and returned verbatim on replay.</summary>
public sealed record BookingJobResponse(int StatusCode, string JsonBody);

public interface IBookingJobResponseFactory
{
    BookingJobResponse Create(BookingJobView outcome);
}
