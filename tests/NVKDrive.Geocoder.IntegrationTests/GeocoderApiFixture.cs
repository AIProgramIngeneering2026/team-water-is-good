using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NVKDrive.Api;

namespace NVKDrive.Geocoder.IntegrationTests;

internal sealed class GeocoderApiFixture : IAsyncDisposable
{
    internal const string ValidResponse = """
        {"response":{"GeoObjectCollection":{"featureMember":[
          {"GeoObject":{"name":"Екатеринбург","Point":{"pos":"60.60 56.84"}}}
        ]}}}
        """;

    private readonly WebApplication _app;

    private GeocoderApiFixture(WebApplication app, GeocoderFake fake)
    {
        _app = app;
        Fake = fake;
        Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(15) };
    }

    internal HttpClient Client { get; }
    internal GeocoderFake Fake { get; }

    internal static async Task<GeocoderApiFixture> StartAsync(
        TimeSpan? attemptTimeout = null, TimeSpan? operationTimeout = null)
    {
        var fake = await GeocoderFake.StartAsync();
        WebApplication? app = null;
        try
        {
            var builder = CreateHost();
            var settings = new Dictionary<string, string?>
            {
                ["Geocoder:BaseUrl"] = new Uri(fake.Address, "/v1/").AbsoluteUri,
                ["Geocoder:ApiKey"] = "local-test-key",
                ["Geocoder:AttemptTimeout"] = attemptTimeout?.ToString("c", CultureInfo.InvariantCulture),
                ["Geocoder:OperationTimeout"] = operationTimeout?.ToString("c", CultureInfo.InvariantCulture)
            };
            builder.Configuration.AddInMemoryCollection(settings.Where(setting => setting.Value is not null));
            builder.Services.AddGeocoding(builder.Configuration);
            builder.Services.AddAuthorizationBuilder().AddPolicy("BookingJobCaller",
                policy => policy.RequireAssertion(_ => true));
            app = builder.Build();
            app.MapGeocoding();
            await app.StartAsync();
            return new GeocoderApiFixture(app, fake);
        }
        catch
        {
            if (app is not null)
                await app.DisposeAsync();
            await fake.DisposeAsync();
            throw;
        }
    }

    internal static WebApplicationBuilder CreateHost()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        return builder;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        try
        {
            await _app.DisposeAsync();
        }
        finally
        {
            await Fake.DisposeAsync();
        }
    }
}
