using System.Globalization;
using System.Net;
using System.Text.Json;

namespace NVKDrive.Infrastructure.Geocoding;

internal static class YandexGeocoderResponse
{
    internal static async Task<IReadOnlyList<GeocodedLocation>> ReadResponseAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode != HttpStatusCode.OK ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw InvalidResponse();
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var collection = GetProperty(GetProperty(document.RootElement, "response"), "GeoObjectCollection");
            var members = GetProperty(collection, "featureMember");
            if (members.ValueKind != JsonValueKind.Array)
                throw InvalidResponse();

            var locations = new List<GeocodedLocation>(members.GetArrayLength());
            foreach (var member in members.EnumerateArray())
            {
                var location = GetProperty(member, "GeoObject");
                var name = GetString(location, "name");
                if (name.Length > 500)
                    throw InvalidResponse();

                var coordinates = GetString(GetProperty(location, "Point"), "pos")
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);

                if (coordinates.Length != 2 ||
                    !TryParseCoordinate(coordinates[0], 180, out var longitude) ||
                    !TryParseCoordinate(coordinates[1], 90, out var latitude))
                {
                    throw InvalidResponse();
                }

                locations.Add(GeocodedLocation.FromProvider(name, longitude, latitude, GetProviderUri(location)));
            }

            return locations;
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    private static JsonElement GetProperty(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
            throw InvalidResponse();

        return value;
    }

    private static string GetString(JsonElement element, string property)
    {
        var value = GetProperty(element, property);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text || string.IsNullOrWhiteSpace(text))
            throw InvalidResponse();

        return text;
    }

    private static string? GetProviderUri(JsonElement location) =>
        location.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String
            ? uri.GetString()
            : null;

    private static bool TryParseCoordinate(string text, double limit, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        double.IsFinite(value) && Math.Abs(value) <= limit;

    private static GeocoderException InvalidResponse() => new(GeocoderFailure.InvalidResponse);
}
