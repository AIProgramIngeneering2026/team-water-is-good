using NVKDrive.Application.Bookings;
using NVKDrive.Domain.Bookings;

namespace NVKDrive.Api;

public sealed class BookingJobResponseFactory : IBookingJobResponseFactory
{
    public BookingJobResponse Create(BookingJobView outcome)
    {
        if (outcome.Status == BookingJobStatus.Confirmed && outcome.Result is not null)
            return ApiResponses.Job(201, outcome);

        if (outcome.Status != BookingJobStatus.Failed || outcome.Error is not { } error)
            throw new InvalidOperationException("A booking response requires a final job outcome.");

        var failure = DescribeFailure(error);
        return ApiResponses.ErrorSnapshot(failure.Status, failure.Error.Code, failure.Error.Message,
            failure.Error.Field, outcome.Id);
    }

    internal static (int Status, BookingJobError Error) DescribeFailure(BookingJobError error)
    {
        var status = error.Code switch
        {
            "VALIDATION_ERROR" or "INVALID_PARAMETER" or "INVALID_OPERATION" or "INVALID_SEAT_COUNT"
                or "BOOKING_FOR_OTHERS_REQUIRED" => 400,
            "TRIP_NOT_FOUND" => 404,
            "INSUFFICIENT_SEATS" or "SELF_BOOKING" or "TRIP_NOT_ACTIVE" or "INVALID_JOB_TRANSITION"
                or "INVALID_JOB_STATE" or "JOB_LEASE_EXPIRED" => 409,
            "PROCESSING_INTERRUPTED" => 500,
            _ => 0
        };
        if (status == 0)
            return (500, new BookingJobError("INTERNAL_ERROR", "The request could not be completed."));

        var code = error.Code switch
        {
            "INVALID_PARAMETER" => "VALIDATION_ERROR",
            "INVALID_JOB_TRANSITION" or "JOB_LEASE_EXPIRED" => "INVALID_JOB_STATE",
            _ => error.Code
        };
        return (status, error with { Code = code });
    }
}
