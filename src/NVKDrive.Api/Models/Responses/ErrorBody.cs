namespace NVKDrive.Api.Models.Responses;

internal sealed record ErrorBody(string Code, string Message, string? Field, ErrorDetails? Details);
