using NVKDrive.Application.Bookings;
using NVKDrive.Application.Dispatching;
using NVKDrive.Application.Tools;
using NVKDrive.Application.Trips;
using NVKDrive.Domain.Bookings;
using NVKDrive.Domain.Trips;
using NVKDrive.Infrastructure.Storage;

namespace NVKDrive.Core.Tests.Integration;

public sealed class CoreFlowTests
{
    private readonly Trip trip = new(Guid.NewGuid(), Guid.NewGuid(), 2, DateTimeOffset.UtcNow, null);
    private readonly Guid passenger = Guid.NewGuid();

    [Fact]
    public async Task Booking_then_completion_closes_job_and_booking()
    {
        var job = new BookingJob(Guid.NewGuid());
        var (store, dispatcher) = CreateCore(job);
        Assert.Equal(BookingJobStatus.Created, dispatcher.GetJob(job.Id)!.Status);

        var booked = Assert.IsType<ToolResult<BookingResult>.Success>(await Book(dispatcher, job, 1));
        Assert.Equal(1, booked.Value.RemainingSeats);
        Assert.Equal(BookingJobStatus.Confirmed, dispatcher.GetJob(job.Id)!.Status);

        var completion = await dispatcher.DispatchAsync<TripCompletionCommand, TripCompletionResult>(
            "trip-completion", new(trip.Id, CompletionReason.Manual), trip.DriverId);
        Assert.Equal(1, Assert.IsType<ToolResult<TripCompletionResult>.Success>(completion).Value.CompletedBookingsCount);
        Assert.Equal(BookingJobStatus.Completed, dispatcher.GetJob(job.Id)!.Status);
        await using var session = await store.BeginAsync(trip.Id, CancellationToken.None);
        Assert.Equal(TripStatus.Completed, session.FindTrip(trip.Id)!.Status);
        Assert.Equal(BookingJobStatus.Completed, session.FindBooking(booked.Value.BookingId)!.Status);
        Assert.Equal(1, session.FindTrip(trip.Id)!.RemainingSeats);
    }

    [Fact]
    public async Task Concurrent_booking_of_last_seats_has_one_winner()
    {
        var first = new BookingJob(Guid.NewGuid());
        var second = new BookingJob(Guid.NewGuid());
        var (store, dispatcher) = CreateCore(first, second);

        var results = await Task.WhenAll(
            Task.Run(() => Book(dispatcher, first, 2)),
            Task.Run(() => Book(dispatcher, second, 2)));

        Assert.Single(results.OfType<ToolResult<BookingResult>.Success>());
        Assert.Equal("INSUFFICIENT_SEATS",
            Assert.Single(results.OfType<ToolResult<BookingResult>.Failure>()).Error.Code);
        await using var session = await store.BeginAsync(trip.Id, CancellationToken.None);
        Assert.Equal(0, session.FindTrip(trip.Id)!.RemainingSeats);
        Assert.Single(session.GetBookings(trip.Id));
    }

    [Fact]
    public async Task Cancellation_restores_seats_once()
    {
        var job = new BookingJob(Guid.NewGuid());
        var (store, dispatcher) = CreateCore(job);
        var booking = Assert.IsType<ToolResult<BookingResult>.Success>(await Book(dispatcher, job, 2)).Value;
        var cancel = new BookingCommand(BookingOperation.CancelByPassenger, Guid.Empty, booking.BookingId, null, null);

        var first = await dispatcher.DispatchAsync<BookingCommand, BookingResult>("booking", cancel, passenger);
        var second = await dispatcher.DispatchAsync<BookingCommand, BookingResult>("booking", cancel, passenger);

        Assert.Equal(2, Assert.IsType<ToolResult<BookingResult>.Success>(first).Value.RemainingSeats);
        Assert.Equal("INVALID_BOOKING_STATE", Assert.IsType<ToolResult<BookingResult>.Failure>(second).Error.Code);
        Assert.Equal(BookingJobStatus.CancelledByPassenger, dispatcher.GetJob(job.Id)!.Status);
        await using var session = await store.BeginAsync(trip.Id, CancellationToken.None);
        Assert.Equal(2, session.FindTrip(trip.Id)!.RemainingSeats);
    }

    [Fact]
    public async Task Cancellation_cannot_claim_another_job()
    {
        var bookedJob = new BookingJob(Guid.NewGuid());
        var unrelatedJob = new BookingJob(Guid.NewGuid());
        var (store, dispatcher) = CreateCore(bookedJob, unrelatedJob);
        var booking = Assert.IsType<ToolResult<BookingResult>.Success>(await Book(dispatcher, bookedJob, 1)).Value;
        var cancel = new BookingCommand(BookingOperation.CancelByPassenger, Guid.Empty, booking.BookingId, null, null);

        var result = await dispatcher.DispatchBookingAsync<BookingCommand, BookingResult>(
            "booking", unrelatedJob.Id, cancel, passenger);

        Assert.Equal("INVALID_PARAMETER", Assert.IsType<ToolResult<BookingResult>.Failure>(result).Error.Code);
        Assert.Equal(BookingJobStatus.Created, dispatcher.GetJob(unrelatedJob.Id)!.Status);
        Assert.Equal(BookingJobStatus.Confirmed, dispatcher.GetJob(bookedJob.Id)!.Status);
        Assert.Equal(BookingJobStatus.Confirmed, store.FindBooking(booking.BookingId)!.Status);
        await using var session = await store.BeginAsync(trip.Id, CancellationToken.None);
        Assert.Equal(1, session.FindTrip(trip.Id)!.RemainingSeats);
    }

    [Fact]
    public async Task Automatic_completion_without_trip_times_returns_time_required()
    {
        var untimed = trip with { DepartureTime = null };
        var store = new InMemoryCoreStore([untimed]);
        var registry = new ToolRegistry();
        registry.Register<TripCompletionCommand, TripCompletionResult>(
            "trip-completion", session => new TripCompletionTool(session, TimeProvider.System));
        var dispatcher = new Dispatcher(registry, store, TimeProvider.System, TimeSpan.FromMinutes(1));

        var result = await dispatcher.DispatchAsync<TripCompletionCommand, TripCompletionResult>(
            "trip-completion", new(untimed.Id, CompletionReason.Automatic));

        Assert.Equal("TIME_REQUIRED", Assert.IsType<ToolResult<TripCompletionResult>.Failure>(result).Error.Code);
        await using var session = await store.BeginAsync(untimed.Id, CancellationToken.None);
        Assert.Equal(TripStatus.Active, session.FindTrip(untimed.Id)!.Status);
    }

    private Task<ToolResult<BookingResult>> Book(Dispatcher dispatcher, BookingJob job, int seats) =>
        dispatcher.DispatchBookingAsync<BookingCommand, BookingResult>(
            "booking", job.Id, new(BookingOperation.Create, trip.Id, null, seats, seats > 1), passenger);

    private (InMemoryCoreStore Store, Dispatcher Dispatcher) CreateCore(params BookingJob[] jobs)
    {
        var store = new InMemoryCoreStore([trip], jobs);
        var registry = new ToolRegistry();
        registry.Register<BookingCommand, BookingResult>("booking", session => new BookingTool(session));
        registry.Register<TripCompletionCommand, TripCompletionResult>(
            "trip-completion", session => new TripCompletionTool(session, TimeProvider.System));
        return (store, new Dispatcher(registry, store, TimeProvider.System, TimeSpan.FromMinutes(1)));
    }
}