using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using NVKDrive.Infrastructure.Geocoding;

namespace NVKDrive.Geocoder.IntegrationTests;

public sealed class GeocodingSuccessTests
{
    [Theory]
    [InlineData(null, "10", "yandex-coordinates:60.6,56.84")]
    [InlineData(2, "2", "ymapsbm1://geo?test")]
    public async Task Maps_provider_location_to_project_response(int? limit, string expectedLimit, string expectedProviderId)
    {
        await using var fixture = await GeocoderApiFixture.StartAsync();
        var address = "Екатеринбург, проспект Ленина & центр";
        string? providerQuery = null;
        string? providerFormat = null;
        string? providerLanguage = null;
        string? providerKey = null;
        string? providerLimit = null;
        fixture.Fake.Enqueue(context =>
        {
            providerQuery = context.Request.Query["geocode"].ToString();
            providerFormat = context.Request.Query["format"].ToString();
            providerLanguage = context.Request.Query["lang"].ToString();
            providerKey = context.Request.Query["apikey"].ToString();
            providerLimit = context.Request.Query["results"].ToString();
            context.Response.ContentType = "application/json; charset=utf-8";
            var payload = limit.HasValue
                ? GeocoderApiFixture.ValidResponse.Replace("\"Point\"", "\"uri\":\"ymapsbm1://geo?test\",\"Point\"")
                : GeocoderApiFixture.ValidResponse;
            return context.Response.WriteAsync(payload, context.RequestAborted);
        });

        var target = $"/locations?query={Uri.EscapeDataString(address)}";
        if (limit.HasValue)
            target += $"&limit={limit.Value}";
        using var response = await fixture.Client.GetAsync(target);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var location = Assert.Single((await response.Content.ReadFromJsonAsync<GeocodedLocation[]>())!);
        Assert.Equal(new GeocodedLocation(expectedProviderId, "Екатеринбург", 60.60, 56.84), location);
        Assert.Equal(1, fixture.Fake.RequestCount);
        Assert.Equal(address, providerQuery);
        Assert.Equal("json", providerFormat);
        Assert.Equal("ru_RU", providerLanguage);
        Assert.Equal("local-test-key", providerKey);
        Assert.Equal(expectedLimit, providerLimit);
    }
}
