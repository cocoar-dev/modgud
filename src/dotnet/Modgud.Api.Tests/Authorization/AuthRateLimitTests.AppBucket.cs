using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Modgud.Application.Services;
using Modgud.Domain.OAuth.Common;
using Modgud.Domain.Realms;
using Modgud.Infrastructure.Email;

namespace Modgud.Api.Tests.Authorization;

/// <summary>
/// The App budget: charged per proof that is really sent, never visible in the response,
/// and separate per App (B8-AJ-03: on a host without an App pin the authenticated client's
/// App counts) and for anonymous callers.
/// </summary>
public partial class AuthRateLimitTests
{
    [Fact]
    public async Task Clients_of_different_apps_spend_their_own_mail_budget_silently()
    {
        var ct = TestContext.Current.CancellationToken;
        var appA = await CreateAppAsync("rl-bucket-a");
        var appB = await CreateAppAsync("rl-bucket-b");
        await CreateAppClientAsync("rl-bucket-client-a", appA.Id);
        await CreateAppClientAsync("rl-bucket-client-b", appB.Id);
        var mails = await SetUpAppBudgetAsync(1, "budget-a1", "budget-a2", "budget-b1");
        var a = ("rl-bucket-client-a", "rl-bucket-client-a-secret");
        var b = ("rl-bucket-client-b", "rl-bucket-client-b-secret");
        var anon = Factory.CreateClient();

        var sent = await SendAsync(anon, null, "budget-a1@example.test", basic: a);
        var withheld = await SendAsync(anon, null, "budget-a2@example.test", basic: a);
        var other = await SendAsync(anon, null, "budget-b1@example.test", basic: b);
        await WaitForQueuedMailsAsync();

        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withheld.StatusCode);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal(await sent.Content.ReadAsStringAsync(ct), await withheld.Content.ReadAsStringAsync(ct));
        Assert.NotNull(mails.GetLastEmailTo("budget-a1@example.test"));
        Assert.Null(mails.GetLastEmailTo("budget-a2@example.test"));
        Assert.NotNull(mails.GetLastEmailTo("budget-b1@example.test"));
    }

    [Fact]
    public async Task An_authenticated_client_keeps_its_own_mail_budget()
    {
        var app = await CreateAppAsync("rl-shared");
        await CreateAppClientAsync("rl-shared-client", app.Id);
        // Same host, same App for both: the case where the App alone does not separate them.
        const string host = "rl-shared.localhost";
        await MapApplicationDomainsAsync((host, app.Id));
        var mails = await SetUpAppBudgetAsync(1, "shared-anon1", "shared-anon2", "shared-client");
        var anon = Factory.CreateClient();

        // Unknown addresses send nothing and cost nothing.
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(anon, null, $"shared-none{i}@nowhere.example", host: host)).StatusCode);
        await SendAsync(anon, null, "shared-anon1@example.test", host: host);
        await SendAsync(anon, null, "shared-anon2@example.test", host: host);
        await SendAsync(anon, null, "shared-client@example.test", host: host, basic: ("rl-shared-client", "rl-shared-client-secret"));
        await WaitForQueuedMailsAsync();

        Assert.NotNull(mails.GetLastEmailTo("shared-anon1@example.test"));
        Assert.Null(mails.GetLastEmailTo("shared-anon2@example.test"));
        Assert.NotNull(mails.GetLastEmailTo("shared-client@example.test"));
    }

    private async Task<InMemoryEmailService> SetUpAppBudgetAsync(int appLimit, params string[] users)
    {
        await EnableRealmNativeGrantsAsync();
        foreach (var name in users)
            await Factory.CreateTestUserWithIdentityAsync(acronym: name, email: $"{name}@example.test", isRealmAdmin: false);
        await PatchAsync(Policy("native-otp", source: Rule(50, 60), target: Rule(50, 60), client: Rule(50, 60), app: Rule(appLimit, 60)),
            mode: RateLimitEnforcementMode.Enforce);
        var mails = Factory.Services.GetRequiredService<InMemoryEmailService>();
        mails.Clear();
        return mails;
    }

    private async Task CreateAppClientAsync(string clientId, Guid appId)
    {
        using var scope = Factory.Services.CreateScope();
        var admin = scope.ServiceProvider.GetRequiredService<OAuthAdminService>();
        var result = await admin.CreateClientAsync(
            ClientDto(clientId, OAuthClientTypes.Confidential, []) with { AppIds = [appId.ToString()] },
            TestContext.Current.CancellationToken);
        if (result.IsError)
            throw new InvalidOperationException(string.Join(", ", result.Errors.Select(e => $"{e.Code}: {e.Description}")));
    }
}
