using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NVKDrive.Domain.Bookings;
using NVKDrive.Domain.Trips;

namespace NVKDrive.Infrastructure.Storage.Postgres;

public sealed class BookingDbContext(DbContextOptions<BookingDbContext> options) : DbContext(options)
{
    public DbSet<Trip> Trips => Set<Trip>();
    internal DbSet<Booking> Bookings => Set<Booking>();
    internal DbSet<BookingJobRow> Jobs => Set<BookingJobRow>();
    internal DbSet<IdempotencyRequestRow> Requests => Set<IdempotencyRequestRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Trip>(trip =>
        {
            trip.ToTable("trips", table => table.HasCheckConstraint("CK_trips_remaining", "\"RemainingSeats\" >= 0"));
            trip.Property(row => row.Id).ValueGeneratedNever();
            var utc = new ValueConverter<DateTimeOffset, DateTimeOffset>(
                value => value.ToUniversalTime(), value => value);
            trip.Property(row => row.DepartureTime).HasConversion(utc);
            trip.Property(row => row.ArrivalTime).HasConversion(utc);
            trip.Property(row => row.CompletedAt).HasConversion(utc);
        });

        modelBuilder.Entity<BookingJobRow>(job =>
        {
            job.ToTable("booking_jobs");
            job.Property(row => row.Id).ValueGeneratedNever();
            job.Property(row => row.ResultJson).HasColumnType("jsonb");

            // An attempted booking can refer to an unknown trip; the rejected job must survive.
            job.HasIndex(row => new { row.UserId, row.Id });
        });

        modelBuilder.Entity<Booking>(booking =>
        {
            booking.ToTable("bookings", table => table.HasCheckConstraint("CK_bookings_seats", "\"SeatCount\" > 0"));
            booking.Property(row => row.Id).ValueGeneratedNever();
            booking.HasOne<Trip>().WithMany().HasForeignKey(row => row.TripId).OnDelete(DeleteBehavior.Restrict);
            booking.HasOne<BookingJobRow>().WithOne().HasForeignKey<Booking>(row => row.JobId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IdempotencyRequestRow>(request =>
        {
            request.ToTable("idempotency_requests");
            request.HasKey(row => new { row.UserId, row.Key });
            request.HasOne<BookingJobRow>().WithOne().HasForeignKey<IdempotencyRequestRow>(row => row.JobId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
