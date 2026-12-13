using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CloudSwitch.Notifications.Authentication;
using Xunit;

namespace CloudSwitch.Notifications.Tests;

public sealed class AuthenticationTests(NotificationsFactory factory) : IClassFixture<NotificationsFactory>
{
    [Fact]
    public async Task Valid_jwt_maps_issuer_and_subject_to_the_internal_account()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.CreateToken(subject: "other"));
        using var response = await client.GetAsync("/api/v1/account");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var account = (await response.Content.ReadFromJsonAsync<NotificationAccount>())!;
        Assert.Equal(NotificationsFactory.OtherId, account.Id);
        Assert.Equal(NotificationsFactory.Issuer, account.Issuer);
        Assert.Equal("other", account.Subject);
    }

    [Theory]
    [InlineData("wrong-key")]
    [InlineData("expired")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("unsigned")]
    [InlineData("no-expiry")]
    public async Task Invalid_jwt_is_rejected(string failure)
    {
        using var client = factory.CreateClient();
        var token = failure switch
        {
            "wrong-key" => factory.CreateToken(wrongKey: true),
            "expired" => factory.CreateToken(expires: DateTime.UtcNow.AddMinutes(-10)),
            "issuer" => factory.CreateToken(issuer: "https://attacker.example.test"),
            "audience" => factory.CreateToken(audience: "another-service"),
            "unsigned" => factory.CreateToken(signed: false),
            _ => factory.CreateToken(includeExpiry: false)
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.GetAsync("/api/v1/account");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Browser_token_is_accepted_only_on_the_hub_route()
    {
        var token = factory.CreateToken();
        using var client = factory.CreateClient();
        using var account = await client.GetAsync($"/api/v1/account?access_token={token}");
        Assert.Equal(HttpStatusCode.Unauthorized, account.StatusCode);

        using var hub = await client.GetAsync($"/hubs/updates?access_token={token}");
        Assert.Equal(HttpStatusCode.BadRequest, hub.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var authorized = await client.GetAsync("/api/v1/account");
        Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
    }

    [Fact]
    public async Task Liveness_and_metrics_are_available_anonymously()
    {
        using var client = factory.CreateClient();
        using var health = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var metrics = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, metrics.StatusCode);
        Assert.Equal("text/plain", metrics.Content.Headers.ContentType?.MediaType);
    }
}
