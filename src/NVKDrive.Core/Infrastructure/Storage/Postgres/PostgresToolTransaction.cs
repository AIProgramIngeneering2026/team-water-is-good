using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NVKDrive.Application.Bookings;
using NVKDrive.Application.Storage;
using NVKDrive.Application.Tools;
using NVKDrive.Domain.Bookings;
using NVKDrive.Domain.Trips;

namespace NVKDrive.Infrastructure.Storage.Postgres;

internal sealed class PostgresToolTransaction(
    BookingDbContext db, IDbContextTransaction transaction, Guid sessionTripId) : IBookingJobTransaction
{
    private bool disposed;
    private bool committed;

    public Trip? FindTrip(Guid tripId) => db.Trips.Find(tripId);

    public Booking? FindBooking(Guid bookingId) => db.Bookings.Find(bookingId);

    public BookingJob? FindJob(Guid jobId) => PostgresBookingJobStore.LockJob(db, jobId)?.ToDomain();

    public IEnumerable<Booking> GetBookings(Guid tripId)
    {
        db.Bookings.Where(booking => booking.TripId == tripId).Load();
        return db.Bookings.Local.Where(booking => booking.TripId == tripId).ToArray();
    }

    public void Save(Trip trip)
    {
        EnsureTripScope(trip.Id);
        Stage(db.Trips, trip.Id, trip);
    }

    public void Save(Booking booking)
    {
        EnsureTripScope(booking.TripId);
        Stage(db.Bookings, booking.Id, booking);
    }

    public void Save(BookingJob job)
    {
        var row = PostgresBookingJobStore.LockJob(db, job.Id)
            ?? throw new InvalidOperationException("The booking job must be registered before it can be saved.");
        row.Apply(job);
    }

    public ToolError? Commit(Guid? jobId = null, Func<BookingJob, ToolError?>? update = null)
    {
        EnsureActive();
        if (jobId is Guid id)
        {
            var row = PostgresBookingJobStore.LockJob(db, id);
            var error = PostgresBookingJobStore.ApplyTransition(
                row, update ?? throw new ArgumentNullException(nameof(update)));
            if (error is not null)
                return error;
        }

        CommitChanges();
        return null;
    }

    public ToolError? CommitBooking(
        Guid jobId, Func<BookingJob, ToolError?> transition,
        BookingResult result, IBookingJobResponseFactory responses)
    {
        EnsureActive();
        var job = PostgresBookingJobStore.LockJob(db, jobId);
        var error = PostgresBookingJobStore.ApplyTransition(job, transition);
        if (error is not null)
            return error;

        if (job!.Status != BookingJobStatus.Confirmed)
            throw new InvalidOperationException("Finalizing a successful booking requires a confirmed job.");

        job.ResultJson = JsonSerializer.Serialize(result);
        var request = db.Requests.Single(row => row.JobId == jobId);
        request.SetResponse(responses.Create(job.ToView()));
        CommitChanges();
        return null;
    }

    private void Stage<TEntity>(DbSet<TEntity> entities, Guid id, TEntity replacement) where TEntity : class
    {
        var existing = entities.Find(id);
        if (existing is null)
            entities.Add(replacement);
        else
            db.Entry(existing).CurrentValues.SetValues(replacement);
    }

    private void CommitChanges()
    {
        db.SaveChanges();
        transaction.Commit();
        committed = true;
    }

    private void EnsureTripScope(Guid tripId)
    {
        if (tripId != sessionTripId)
            throw new InvalidOperationException("The session can only write to its own trip.");
    }

    private void EnsureActive()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (committed)
            throw new InvalidOperationException("The session is already committed.");
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
            return;

        disposed = true;
        try
        {
            await transaction.DisposeAsync();
        }
        finally
        {
            await db.DisposeAsync();
        }
    }
}
