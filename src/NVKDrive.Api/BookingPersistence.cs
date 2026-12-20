using Microsoft.EntityFrameworkCore;
using NVKDrive.Application.Bookings;
using NVKDrive.Application.Dispatching;
using NVKDrive.Application.Storage;
using NVKDrive.Domain.Trips;
using NVKDrive.Infrastructure.Storage.Postgres;

namespace NVKDrive.Api;

internal static class BookingPersistence
{
    public static void AddBookingPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Bookings")
            ?? throw new InvalidOperationException("ConnectionStrings:Bookings is required.");
        services.AddDbContextFactory<BookingDbContext>(options =>
        {
            options.UseNpgsql(connectionString);
            if (configuration.GetValue<bool>("Bookings:SeedDemoTrip"))
                options.UseAsyncSeeding(SeedDemoTripAsync);
        });

        services.AddSingleton<IBookingJobStore, PostgresBookingJobStore>();
        services.AddSingleton<IBookingJobOperations, BookingJobOperations>();
        services.AddSingleton<Dispatcher>(provider =>
        {
            var registry = new ToolRegistry();
            registry.Register<BookingCommand, BookingResult>(
                BookingJobOperations.CreateOperation, session => new BookingTool(session));
            return new Dispatcher(registry, provider.GetRequiredService<IBookingJobStore>(),
                TimeProvider.System, TimeSpan.FromSeconds(30),
                provider.GetRequiredService<IBookingJobResponseFactory>(),
                provider.GetRequiredService<ILogger<Dispatcher>>());
        });
    }

    private static async Task SeedDemoTripAsync(DbContext context, bool _, CancellationToken cancellationToken)
    {
        var trips = ((BookingDbContext)context).Trips;
        var tripId = Guid.Parse("10000000-0000-0000-0000-000000000001");
        if (await trips.AnyAsync(trip => trip.Id == tripId, cancellationToken))
            return;

        var driverId = Guid.Parse("20000000-0000-0000-0000-000000000001");
        trips.Add(new Trip(tripId, driverId, 4, DateTimeOffset.UtcNow.AddDays(1), null));
        await context.SaveChangesAsync(cancellationToken);
    }
}
