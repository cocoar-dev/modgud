using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Modgud.Application.Services;
using Modgud.Domain.OAuth.Common;
using Modgud.Domain.Realms;

namespace Modgud.Api.Tests.Authorization;

/// <summary>The client ceiling at the token endpoint: per client once it has authenticated,
/// per client and source while the <c>client_id</c> is only claimed.</summary>
public partial class AuthRateLimitTests
{
    [Fact]
    public async Task A_public_client_is_limited_per_source_at_the_token_endpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        using (var scope = Factory.Services.CreateScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<OAuthAdminService>().CreateClientAsync(
                ClientDto("rl-token-public", OAuthClientTypes.Public, []) with { ClientSecret = null }, ct);
            Assert.False(created.IsError, created.IsError ? created.FirstError.Description : "");
        }
        await PatchAsync(Policy("oauth-token", source: Rule(50, 60), client: Rule(2, 60)), mode: RateLimitEnforcementMode.Enforce);

        for (var i = 0; i < 2; i++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await RedeemAsync("rl-token-public", "device-a")).StatusCode);
        var rejected = await RedeemAsync("rl-token-public", "device-a");
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.Equal("client", (await rejected.Content.ReadFromJsonAsync<Limited>(JsonOptions, ct))!.Dimension);

        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await RedeemAsync("rl-token-public", "device-b")).StatusCode);
    }

    [Fact]
    public async Task A_confidential_client_is_not_charged_without_its_secret()
    {
        await CreateConfidentialClientAsync("rl-token-conf", capabilities: []);
        await PatchAsync(Policy("oauth-token", source: Rule(50, 60), client: Rule(1, 60)), mode: RateLimitEnforcementMode.Enforce);

        for (var i = 0; i < 3; i++)
        {
            Assert.False((await RedeemAsync("rl-token-conf", "stranger")).IsSuccessStatusCode);
            Assert.False((await RedeemAsync("rl-token-conf", "stranger", secret: "wrong")).IsSuccessStatusCode);
        }

        // The client's own first request is within its budget, the second one is not.
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await RedeemAsync("rl-token-conf", "own", "rl-token-conf-secret")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await RedeemAsync("rl-token-conf", "own", "rl-token-conf-secret")).StatusCode);
    }

    /// <summary>Redeems an invented code; what matters is only whether the limiter answers.</summary>
    private Task<HttpResponseMessage> RedeemAsync(string clientId, string source, string? secret = null)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = CocoarGrantTypes.Otp,
            ["username"] = "nobody@nowhere.example",
            ["otp_code"] = "000000",
        };
        if (secret is null) form["client_id"] = clientId;
        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/token") { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Test-RateLimit", $"auth-rl-token-{source}");
        if (secret is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{secret}")));
        return Client.SendAsync(request, TestContext.Current.CancellationToken);
    }
}
