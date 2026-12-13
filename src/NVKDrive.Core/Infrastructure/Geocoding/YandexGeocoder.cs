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
        var locations = await YandexGeocoderResponse.ReadResponseAsync(response, cancellationToken);
        return locations.Count <= limit ? locations : locations.Take(limit).ToArray();
    }
}
