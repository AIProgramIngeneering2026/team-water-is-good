namespace NVKDrive.Infrastructure.Geocoding;

internal static class YandexGeocoderRequestPolicy
{
    private const int MaxAttempts = 2;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);

    internal static async Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> executeAttempt,
        TimeSpan attemptTimeout,
        TimeSpan operationTimeout,
        CancellationToken cancellationToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        operation.CancelAfter(operationTimeout);

        try
        {
            for (var attemptNumber = 1; ; attemptNumber++)
            {
                operation.Token.ThrowIfCancellationRequested();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
                attempt.CancelAfter(attemptTimeout);

                try
                {
                    var result = await executeAttempt(attempt.Token);
                    attempt.Token.ThrowIfCancellationRequested();
                    return result;
                }
                catch (OperationCanceledException) when (
                    attempt.IsCancellationRequested && !operation.IsCancellationRequested)
                {
                    if (attemptNumber == MaxAttempts)
                        throw new GeocoderException(GeocoderFailure.Timeout);
                }
                catch (Exception exception) when (IsUpstreamUnavailable(exception))
                {
                    operation.Token.ThrowIfCancellationRequested();
                    if (attemptNumber == MaxAttempts || !IsTransient(exception))
                        throw new GeocoderException(GeocoderFailure.Unavailable);
                }
                catch (GeocoderException exception) when (exception.Failure == GeocoderFailure.InvalidResponse)
                {
                    operation.Token.ThrowIfCancellationRequested();
                    throw;
                }

                await Task.Delay(RetryDelay, operation.Token);
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new GeocoderException(GeocoderFailure.Timeout);
        }
    }

    private static bool IsUpstreamUnavailable(Exception exception) =>
        exception is HttpRequestException or IOException
            or GeocoderException { Failure: GeocoderFailure.Transient };

    private static bool IsTransient(Exception exception) =>
        exception is HttpRequestException
            {
                HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded
            }
            or HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }
            or GeocoderException { Failure: GeocoderFailure.Transient };
}
