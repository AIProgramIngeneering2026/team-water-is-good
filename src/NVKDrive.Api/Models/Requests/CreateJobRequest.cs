using System.Text.Json.Serialization;

namespace NVKDrive.Api.Models.Requests;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CreateJobRequest
{
    public required string Operation { get; init; }
    public required Guid TripId { get; init; }
    public required int SeatCount { get; init; }
    public required bool BookingForOthers { get; init; }
}
