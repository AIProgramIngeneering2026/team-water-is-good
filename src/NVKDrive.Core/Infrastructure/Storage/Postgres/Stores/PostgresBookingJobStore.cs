using Microsoft.EntityFrameworkCore;
using NVKDrive.Application.Bookings;
using NVKDrive.Application.Storage;
using NVKDrive.Application.Tools;
using NVKDrive.Domain.Bookings;

namespace NVKDrive.Infrastructure.Storage.Postgres;

public sealed class PostgresBookingJobStore(IDbContextFactory<BookingDbContext> contexts) : IBookingJobStore
{
    public async Task<BookingJobRegistration> RegisterAsync(
        Guid userId, Guid key, CreateBookingJobCommand command, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Serialize concurrent registration of the same pair before attempting either insert.
        // A hash collision can delay another registration, but the key comparison is exact.
        var lockKey = $"{userId:N}:{key:N}";
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);

        var existing = await FindRequestAsync(db, userId, key, cancellationToken);
        if (existing is not null)
            return existing;

        var now = DateTimeOffset.UtcNow;
        var job = new BookingJobRow
        {
            Id = Guid.NewGuid(), UserId = userId, TripId = command.TripId, SeatCount = command.SeatCount,
            BookingForOthers = command.BookingForOthers, Status = BookingJobStatus.Created,
            CreatedAt = now, UpdatedAt = now
        };
        var request = new IdempotencyRequestRow { UserId = userId, Key = key, JobId = job.Id };
        db.Jobs.Add(job);
        db.Requests.Add(request);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return request.ToRegistration(job);
    }

    public async Task<BookingJobView?> FindOwnedAsync(Guid userId, Guid jobId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(
            row => row.Id == jobId && row.UserId == userId, cancellationToken);
        return job?.ToView();
    }

    public async Task<BookingJobRegistration?> FindRequestAsync(
        Guid userId, Guid key, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await FindRequestAsync(db, userId, key, cancellationToken);
    }

    private static async Task<BookingJobRegistration?> FindRequestAsync(
        BookingDbContext db, Guid userId, Guid key, CancellationToken cancellationToken)
    {
        var match = await (
            from request in db.Requests.AsNoTracking()
            join job in db.Jobs.AsNoTracking() on request.JobId equals job.Id
            where request.UserId == userId && request.Key == key
            select new { Request = request, Job = job }).SingleOrDefaultAsync(cancellationToken);
        return match?.Request.ToRegistration(match.Job);
    }

    public BookingJob? FindJob(Guid jobId)
    {
        using var db = contexts.CreateDbContext();
        return db.Jobs.AsNoTracking().SingleOrDefault(row => row.Id == jobId)?.ToDomain();
    }

    public Booking? FindBooking(Guid bookingId)
    {
        using var db = contexts.CreateDbContext();
        return db.Bookings.AsNoTracking().SingleOrDefault(row => row.Id == bookingId);
    }

    public ToolError? UpdateJob(Guid jobId, Func<BookingJob, ToolError?> update)
    {
        using var db = contexts.CreateDbContext();
        using var transaction = db.Database.BeginTransaction();
        var error = ApplyTransition(LockJob(db, jobId), update);
        if (error is not null)
            return error;

        db.SaveChanges();
        transaction.Commit();
        return null;
    }

    public async Task<ToolError?> FinalizeFailureAsync(
        Guid jobId, Func<BookingJob, ToolError?> transition,
        IBookingJobResponseFactory responses, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var locked = await db.Jobs.FromSqlInterpolated(
            $"SELECT * FROM booking_jobs WHERE \"Id\" = {jobId} FOR UPDATE").ToListAsync(cancellationToken);
        var job = locked.SingleOrDefault();
        var error = ApplyTransition(job, transition);
        if (error is not null)
            return error;

        if (job!.Status != BookingJobStatus.Failed)
            throw new InvalidOperationException("Finalizing a failure requires a failed job.");

        var request = await db.Requests.SingleAsync(row => row.JobId == jobId, cancellationToken);
        request.SetResponse(responses.Create(job.ToView()));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return null;
    }

    public async ValueTask<IToolTransaction> BeginAsync(Guid tripId, CancellationToken cancellationToken)
    {
        var db = await contexts.CreateDbContextAsync(cancellationToken);
        try
        {
            var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Trips.FromSqlInterpolated(
                $"SELECT * FROM trips WHERE \"Id\" = {tripId} FOR UPDATE").LoadAsync(cancellationToken);
            return new PostgresToolTransaction(db, transaction, tripId);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    internal static BookingJobRow? LockJob(BookingDbContext db, Guid jobId) =>
        db.Jobs.FromSqlInterpolated($"SELECT * FROM booking_jobs WHERE \"Id\" = {jobId} FOR UPDATE")
            .AsEnumerable().SingleOrDefault();

    internal static ToolError? ApplyTransition(BookingJobRow? row, Func<BookingJob, ToolError?> transition)
    {
        if (row is null)
            return new ToolError("JOB_NOT_FOUND", "Booking job was not found.", "jobId");

        var job = row.ToDomain();
        var error = transition(job);
        if (error is null)
            row.Apply(job);
        return error;
    }
}
