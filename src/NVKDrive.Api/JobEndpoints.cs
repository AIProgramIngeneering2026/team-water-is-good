using System.Security.Claims;
using System.Text.Json;
using NVKDrive.Api.Models.Requests;
using NVKDrive.Application.Bookings;

namespace NVKDrive.Api;

internal static class JobEndpoints
{
    public const string CallerPolicy = "BookingJobCaller";
    private const int MaxRequestBytes = 16 * 1024;

    internal static void MapBookingJobs(this WebApplication app)
    {
        var jobs = app.MapGroup("/jobs").RequireAuthorization(CallerPolicy);
        jobs.MapPost("", (Func<HttpContext, Task<IResult>>)CreateAsync).WithName("createBookingJob");
        jobs.MapGet("/{jobId}", FindAsync).WithName("getBookingJob");
    }

    internal static bool TryGetCallerId(ClaimsPrincipal principal, out Guid userId) =>
        Guid.TryParseExact(principal.FindFirstValue("sub"), "D", out userId) && userId != Guid.Empty;

    private static async Task<IResult> CreateAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.ContentLength > MaxRequestBytes)
            return ApiResponses.PayloadTooLarge();

        if (!request.Headers.TryGetValue("Idempotency-Key", out var keyValues) ||
            keyValues.Count != 1 || !Guid.TryParseExact(keyValues[0], "D", out var key) || key == Guid.Empty)
        {
            return ApiResponses.ValidationError("A valid UUID idempotency key is required.", "Idempotency-Key");
        }

        if (!request.HasJsonContentType())
            return ApiResponses.ValidationError("The request body must be JSON.");

        var cancellationToken = context.RequestAborted;
        var buffer = new byte[MaxRequestBytes + 1];
        var byteCount = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken);
        if (byteCount > MaxRequestBytes)
            return ApiResponses.PayloadTooLarge();

        CreateJobRequest? body;
        try
        {
            body = JsonSerializer.Deserialize<CreateJobRequest>(buffer.AsSpan(0, byteCount), ApiResponses.JsonOptions);
        }
        catch (JsonException exception)
        {
            var field = exception.Path switch
            {
                "$.operation" => "operation",
                "$.tripId" => "tripId",
                "$.seatCount" => "seatCount",
                "$.bookingForOthers" => "bookingForOthers",
                _ => null
            };
            return ApiResponses.ValidationError("The request body is invalid.", field);
        }

        if (body is null)
            return ApiResponses.ValidationError("A JSON request object is required.");
        if (!string.Equals(body.Operation, "CREATE_BOOKING", StringComparison.Ordinal))
            return ApiResponses.Error(400, "INVALID_OPERATION", "The requested operation is not supported.", "operation");
        if (body.TripId == Guid.Empty)
            return ApiResponses.ValidationError("A valid trip UUID is required.", "tripId");
        if (body.SeatCount is < 1 or > 20)
            return ApiResponses.Error(400, "INVALID_SEAT_COUNT", "Seat count must be between 1 and 20.", "seatCount");
        if (body.SeatCount > 1 && !body.BookingForOthers)
        {
            return ApiResponses.Error(400, "BOOKING_FOR_OTHERS_REQUIRED",
                "Booking multiple seats requires this flag.", "bookingForOthers");
        }

        TryGetCallerId(context.User, out var userId);
        var operations = context.RequestServices.GetRequiredService<IBookingJobOperations>();
        var command = new CreateBookingJobCommand(body.TripId, body.SeatCount, body.BookingForOthers);
        var outcome = await operations.CreateAsync(userId, key, command, cancellationToken);
        return outcome switch
        {
            CreateBookingJobOutcome.Finished finished => ApiResponses.Snapshot(finished.Response),
            CreateBookingJobOutcome.InProgress active => ApiResponses.Error(409, "JOB_IN_PROGRESS",
                "The booking job is still processing.", jobId: active.JobId),
            CreateBookingJobOutcome.KeyReused => ApiResponses.Error(409, "IDEMPOTENCY_KEY_REUSED",
                "The idempotency key was used with another request.", "Idempotency-Key"),
            _ => ApiResponses.InternalError()
        };
    }

    private static async Task<IResult> FindAsync(string jobId, HttpContext context, ILoggerFactory loggerFactory)
    {
        if (!Guid.TryParseExact(jobId, "D", out var id) || id == Guid.Empty)
            return ApiResponses.ValidationError("A valid job UUID is required.", "jobId");

        TryGetCallerId(context.User, out var userId);
        var operations = context.RequestServices.GetRequiredService<IBookingJobOperations>();
        var job = await operations.FindAsync(userId, id, context.RequestAborted);
        if (job is not null)
        {
            loggerFactory.CreateLogger(typeof(JobEndpoints).FullName!)
                .LogInformation(new EventId(7103, "BookingJobViewed"),
                    "BookingJobViewed {job_id} {operation} {outcome}",
                    id, "GET_JOB", job.Status.ToString());
        }

        return job is null
            ? ApiResponses.Error(404, "JOB_NOT_FOUND", "The booking job was not found.", "jobId")
            : ApiResponses.Snapshot(ApiResponses.Job(200, job));
    }
}
