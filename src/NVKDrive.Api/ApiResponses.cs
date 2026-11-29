using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NVKDrive.Application.Bookings;

namespace NVKDrive.Api;

internal static class ApiResponses
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper, allowIntegerValues: false) }
    };

    internal static IResult Error(int status, string code, string message, string? field = null, Guid? jobId = null) =>
        Snapshot(ErrorSnapshot(status, code, message, field, jobId));

    internal static BookingJobResponse ErrorSnapshot(
        int status, string code, string message, string? field = null, Guid? jobId = null) =>
        Serialize(status, new ErrorBody(code, message, field, jobId is { } id ? new ErrorDetails(id) : null));

    internal static IResult ValidationError(string message, string? field = null) =>
        Error(400, "VALIDATION_ERROR", message, field);

    internal static IResult Unauthorized() =>
        Error(401, "UNAUTHORIZED", "A valid bearer token is required.");

    internal static IResult PayloadTooLarge() =>
        Error(413, "PAYLOAD_TOO_LARGE", "The request body exceeds 16384 bytes.");

    internal static IResult InternalError() =>
        Snapshot(InternalErrorSnapshot());

    internal static BookingJobResponse InternalErrorSnapshot() =>
        ErrorSnapshot(500, "INTERNAL_ERROR", "The request could not be completed.");

    internal static IResult Snapshot(BookingJobResponse response) =>
        Results.Content(response.JsonBody, "application/json", Encoding.UTF8, response.StatusCode);

    internal static BookingJobResponse Job(int statusCode, BookingJobView job) =>
        Serialize(statusCode, new
        {
            job.Id,
            Operation = "CREATE_BOOKING",
            job.Status,
            Result = job.Result is { } result
                ? result with { Status = JsonNamingPolicy.SnakeCaseUpper.ConvertName(result.Status) }
                : null,
            job.Error
        });

    private static BookingJobResponse Serialize<T>(int status, T body) =>
        new(status, JsonSerializer.Serialize(body, JsonOptions));

    private sealed record ErrorBody(string Code, string Message, string? Field, ErrorDetails? Details);

    private sealed record ErrorDetails(Guid JobId);
}
