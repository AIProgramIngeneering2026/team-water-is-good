using NVKDrive.Application.Bookings;
using NVKDrive.Application.Storage;

namespace NVKDrive.Infrastructure.Storage.Postgres;

internal sealed class IdempotencyRequestRow
{
    public Guid UserId { get; set; }
    public Guid Key { get; set; }
    public Guid JobId { get; set; }
    public int? ResponseStatus { get; set; }
    public string? ResponseBody { get; set; }

    public BookingJobRegistration ToRegistration(BookingJobRow job) => new(
        JobId, job.ToCommand(),
        ResponseStatus is int status && ResponseBody is { } body ? new BookingJobResponse(status, body) : null);

    public void SetResponse(BookingJobResponse response)
    {
        if (ResponseStatus.HasValue)
            throw new InvalidOperationException("The response was already finalized.");

        ResponseStatus = response.StatusCode;
        ResponseBody = response.JsonBody;
    }
}
