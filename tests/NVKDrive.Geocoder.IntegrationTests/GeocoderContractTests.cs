using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using NVKDrive.Infrastructure.Geocoding;

namespace NVKDrive.Geocoder.IntegrationTests;

public sealed class GeocoderContractTests
{
    [Theory]
    [InlineData(StatusCodes.Status200OK, "text/plain")]
    [InlineData(StatusCodes.Status201Created, "application/json")]
    public async Task Rejects_readable_json_with_an_invalid_http_envelope(int statusCode, string contentType)
    {
        await using var fixture = await GeocoderApiFixture.StartAsync();
        EnqueueResponse(fixture, statusCode, contentType, GeocoderApiFixture.ValidResponse);

        using var response = await fixture.Client.GetAsync("/locations?query=address");

        await AssertInvalidResponseAsync(response);
        Assert.Equal(1, fixture.Fake.RequestCount);
    }

    [Fact]
    public async Task Rejects_location_with_out_of_range_latitude()
    {
        await using var fixture = await GeocoderApiFixture.StartAsync();
        var invalidResponse = GeocoderApiFixture.ValidResponse.Replace("60.60 56.84", "56.85 95.00", StringComparison.Ordinal);
        EnqueueResponse(fixture, StatusCodes.Status200OK, "application/json", invalidResponse);

        using var response = await fixture.Client.GetAsync("/locations?query=address");

        await AssertInvalidResponseAsync(response);
        Assert.Equal(1, fixture.Fake.RequestCount);
    }

    [Fact]
    public async Task Returns_an_empty_list_when_the_provider_finds_no_locations()
    {
        await using var fixture = await GeocoderApiFixture.StartAsync();
        EnqueueResponse(fixture, StatusCodes.Status200OK, "application/json",
            """{"response":{"GeoObjectCollection":{"featureMember":[]}}}""");

        using var response = await fixture.Client.GetAsync("/locations?query=address");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty((await response.Content.ReadFromJsonAsync<GeocodedLocation[]>())!);
        Assert.Equal(1, fixture.Fake.RequestCount);
    }

    private static void EnqueueResponse(GeocoderApiFixture fixture, int statusCode, string contentType, string body) =>
        fixture.Fake.Enqueue(context =>
        {
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = contentType;
            return context.Response.WriteAsync(body, context.RequestAborted);
        });

    private static async Task AssertInvalidResponseAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("LOCATION_PROVIDER_UNAVAILABLE", body.RootElement.GetProperty("code").GetString());
    }
}
