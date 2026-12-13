using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace NVKDrive.Geocoder.IntegrationTests;

internal sealed class GeocoderFake : IAsyncDisposable
{
    private readonly ConcurrentQueue<Func<HttpContext, Task>> _responses = new();
    private readonly WebApplication _app;
    private int _requestCount;

    private GeocoderFake(WebApplication app)
    {
        _app = app;
    }

    internal Uri Address => new(_app.Urls.Single());
    internal int RequestCount => Volatile.Read(ref _requestCount);

    internal static async Task<GeocoderFake> StartAsync()
    {
        var app = GeocoderApiFixture.CreateHost().Build();
        var fake = new GeocoderFake(app);
        app.MapGet("/v1/", fake.ServeAsync);
        try
        {
            await app.StartAsync();
            return fake;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    internal void Enqueue(Func<HttpContext, Task> response) => _responses.Enqueue(response);

    private Task ServeAsync(HttpContext context)
    {
        Interlocked.Increment(ref _requestCount);
        if (_responses.TryDequeue(out var response))
            return response(context);

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        return context.Response.WriteAsync("Unexpected geocoder request.", context.RequestAborted);
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
