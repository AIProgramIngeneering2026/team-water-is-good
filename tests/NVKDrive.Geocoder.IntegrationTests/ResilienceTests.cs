using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace NVKDrive.Geocoder.IntegrationTests;

public sealed class ResilienceTests
{
    private const string Search = "/locations?query=Perm";

    [Fact]
    public async Task Body_read_timeout_allows_the_next_attempt_to_succeed()
    {
        await using var fixture = await GeocoderApiFixture.StartAsync(
            attemptTimeout: TimeSpan.FromMilliseconds(500),
            operationTimeout: TimeSpan.FromSeconds(5));
        fixture.Fake.Enqueue(StallWhileWritingBodyAsync);
        fixture.Fake.Enqueue(WriteValidResponseAsync);

        using var response = await fixture.Client.GetAsync(Search);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, fixture.Fake.RequestCount);
    }

    [Fact]
    public async Task Operation_timeout_cancels_a_body_read_before_attempt_timeout()
    {
        await using var fixture = await GeocoderApiFixture.StartAsync(
            attemptTimeout: TimeSpan.FromSeconds(15),
            operationTimeout: TimeSpan.FromMilliseconds(750));
        fixture.Fake.Enqueue(StallWhileWritingBodyAsync);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var response = await fixture.Client.GetAsync(Search, cancellation.Token);

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("LOCATION_PROVIDER_UNAVAILABLE", body.GetProperty("code").GetString());
        Assert.Equal(1, fixture.Fake.RequestCount);
    }

    [Fact]
    public async Task Service_unavailable_is_retried_once_and_can_succeed()
    {
        await using var fixture = await GeocoderApiFixture.StartAsync();
        fixture.Fake.Enqueue(RespondUnavailableAsync);
        fixture.Fake.Enqueue(WriteValidResponseAsync);

        using var response = await fixture.Client.GetAsync(Search);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, fixture.Fake.RequestCount);
    }

    [Fact]
    public async Task Repeated_transient_failure_stops_after_the_second_attempt()
    {
        await using var fixture = await GeocoderApiFixture.StartAsync();
        fixture.Fake.Enqueue(RespondUnavailableAsync);
        fixture.Fake.Enqueue(RespondUnavailableAsync);
        fixture.Fake.Enqueue(WriteValidResponseAsync);

        using var response = await fixture.Client.GetAsync(Search);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("LOCATION_PROVIDER_UNAVAILABLE", body.GetProperty("code").GetString());
        Assert.Equal(2, fixture.Fake.RequestCount);
    }

    [Fact]
    public async Task Forbidden_is_not_retried()
    {
        await using var fixture = await GeocoderApiFixture.StartAsync();
        fixture.Fake.Enqueue(context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });
        fixture.Fake.Enqueue(WriteValidResponseAsync);

        using var response = await fixture.Client.GetAsync(Search);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("LOCATION_PROVIDER_UNAVAILABLE", body.GetProperty("code").GetString());
        Assert.Equal(1, fixture.Fake.RequestCount);
    }

    private static Task RespondUnavailableAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return Task.CompletedTask;
    }

    private static Task WriteValidResponseAsync(HttpContext context)
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(GeocoderApiFixture.ValidResponse);
    }

    private static async Task StallWhileWritingBodyAsync(HttpContext context)
    {
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync("{", context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
        await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
    }
}
