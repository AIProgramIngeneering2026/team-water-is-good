namespace NVKDrive.Infrastructure.Geocoding;

public sealed record GeocodedLocation(string ProviderId, string Name, double Longitude, double Latitude)
{
    internal static GeocodedLocation FromProvider(string name, double longitude, double latitude, string? providerUri)
    {
        var providerId = providerUri?.Trim();
        if (string.IsNullOrEmpty(providerId) || providerId.Length > 200)
            providerId = FormattableString.Invariant($"yandex-coordinates:{longitude:R},{latitude:R}");

        return new GeocodedLocation(providerId, name, longitude, latitude);
    }
}
