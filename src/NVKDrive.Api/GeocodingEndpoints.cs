using Microsoft.Extensions.Options;
using NVKDrive.Infrastructure.Geocoding;

namespace NVKDrive.Api;

public static class GeocodingEndpoints
{
    public static void AddGeocoding(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<GeocoderOptions>(configuration.GetSection(GeocoderOptions.SectionName));
        services.AddHttpClient(nameof(YandexGeocoder), client => client.Timeout = TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .AddTypedClient<YandexGeocoder>((client, serviceProvider) => new YandexGeocoder(
                client, serviceProvider.GetRequiredService<IOptions<GeocoderOptions>>().Value))
            .RemoveAllLoggers(); // The provider requires the key in the query string.
    }

    public static void MapGeocoding(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/locations", SearchAsync).RequireAuthorization(JobEndpoints.CallerPolicy);
    }

    private static async Task<IResult> SearchAsync(
        string? query, int? limit, YandexGeocoder geocoder, CancellationToken cancellationToken)
    {
        var address = query?.Trim();
        if (address is null || address.Length is < 2 or > 200)
            return ApiResponses.ValidationError("The address must contain from 2 to 200 characters.", "query");
        if (limit is < 1 or > 20)
            return ApiResponses.ValidationError("The limit must be from 1 to 20.", "limit");

        try
        {
            return Results.Ok(await geocoder.SearchAsync(address, limit ?? 10, cancellationToken));
        }
        catch (GeocoderException exception)
        {
            return exception.Failure switch
            {
                GeocoderFailure.InvalidResponse => ApiResponses.Error(
                    502, "LOCATION_PROVIDER_UNAVAILABLE", "The geocoder returned an invalid response."),
                GeocoderFailure.Timeout => ApiResponses.Error(
                    504, "LOCATION_PROVIDER_UNAVAILABLE", "The geocoder did not respond in time."),
                _ => ApiResponses.Error(503, "LOCATION_PROVIDER_UNAVAILABLE", "The geocoder is unavailable.")
            };
        }
    }
}
