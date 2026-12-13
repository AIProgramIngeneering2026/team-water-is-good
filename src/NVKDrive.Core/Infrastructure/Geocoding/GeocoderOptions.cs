namespace NVKDrive.Infrastructure.Geocoding;

public sealed class GeocoderOptions
{
    public const string SectionName = "Geocoder";

    public Uri BaseUrl { get; set; } = new("https://geocode-maps.yandex.ru/v1/");
    public string? ApiKey { get; set; }
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan OperationTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
