using System.Text.Json;
using NVKDrive.Application.Bookings;
using NVKDrive.Application.Storage;
using NVKDrive.Domain.Bookings;

namespace NVKDrive.Infrastructure.Storage.Postgres;

internal sealed class BookingJobRow
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid TripId { get; set; }
    public int SeatCount { get; set; }
    public bool BookingForOthers { get; set; }
    public BookingJobStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? LeaseWorkerId { get; set; }
    public string? LeaseToken { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ErrorField { get; set; }
    public string? ResultJson { get; set; }

    public BookingJob ToDomain()
    {
        var lease = LeaseWorkerId is Guid workerId && LeaseToken is { } token && LeaseExpiresAt is { } expiresAt
            ? new JobLease(workerId, token, expiresAt)
            : null;
        return BookingJob.Restore(Id, Status, lease, ReadError());
    }

    public BookingJobView ToView() => new(
        Id, Status, ResultJson is null ? null : JsonSerializer.Deserialize<BookingResult>(ResultJson), ReadError());

    public CreateBookingJobCommand ToCommand() => new(TripId, SeatCount, BookingForOthers);

    public void Apply(BookingJob job)
    {
        Status = job.Status;
        UpdatedAt = DateTimeOffset.UtcNow;
        LeaseWorkerId = job.Lease?.WorkerId;
        LeaseToken = job.Lease?.Token;
        LeaseExpiresAt = job.Lease?.ExpiresAt.ToUniversalTime();
        ErrorCode = job.Error?.Code;
        ErrorMessage = job.Error?.Message;
        ErrorField = job.Error?.Field;
    }

    private BookingJobError? ReadError() =>
        ErrorCode is { } code && ErrorMessage is { } message ? new(code, message, ErrorField) : null;
}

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
