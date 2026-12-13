namespace NVKDrive.Infrastructure.Geocoding;

public enum GeocoderFailure
{
    InvalidResponse,
    Unavailable,
    Timeout,
    Transient
}

public sealed class GeocoderException(GeocoderFailure failure) : Exception
{
    public GeocoderFailure Failure { get; } = failure;
}
