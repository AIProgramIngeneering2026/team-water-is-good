using System.Globalization;
using System.Text.Json;

namespace NVKDrive.Infrastructure.Geocoding;

public sealed class YandexGeocoder(HttpClient client, GeocoderOptions options)
{
    public Task<IReadOnlyList<GeocodedLocation>> SearchAsync(string query, int limit, CancellationToken cancellationToken) =>
        SendOnceAsync(query, limit, cancellationToken);

    private async Task<IReadOnlyList<GeocodedLocation>> SendOnceAsync(string query, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            throw new GeocoderException(GeocoderFailure.Unavailable);

        var uri = new UriBuilder(options.BaseUrl)
        {
            Query = FormattableString.Invariant(
                $"apikey={Uri.EscapeDataString(options.ApiKey)}&geocode={Uri.EscapeDataString(query)}&lang=ru_RU&format=json&results={limit}")
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, uri.Uri);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var locations = await ReadResponseAsync(response, cancellationToken);
        return locations.Count <= limit ? locations : locations.Take(limit).ToArray();
    }

    private static async Task<IReadOnlyList<GeocodedLocation>> ReadResponseAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var members = document.RootElement.GetProperty("response").GetProperty("GeoObjectCollection").GetProperty("featureMember");
        var locations = new List<GeocodedLocation>();
        foreach (var member in members.EnumerateArray())
        {
            var geoObject = member.GetProperty("GeoObject");
            var coordinates = geoObject.GetProperty("Point").GetProperty("pos").GetString()!.Split(' ');
            locations.Add(GeocodedLocation.FromProvider(
                geoObject.GetProperty("name").GetString()!,
                double.Parse(coordinates[0], CultureInfo.InvariantCulture),
                double.Parse(coordinates[1], CultureInfo.InvariantCulture),
                geoObject.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String ? uri.GetString() : null));
        }

        return locations;
    }
}
