using NVKDrive.Application.Bookings;
using NVKDrive.Domain.Bookings;

namespace NVKDrive.Api.Models.Responses;

internal sealed record JobBody(
    Guid Id,
    string Operation,
    BookingJobStatus Status,
    BookingResult? Result,
    BookingJobError? Error);
