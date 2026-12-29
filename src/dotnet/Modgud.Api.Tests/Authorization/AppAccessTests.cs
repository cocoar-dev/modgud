using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Helper;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Modgud.Api.Tests.Infrastructure;
using Modgud.Application.DTOs.Applications;
using Modgud.Application.DTOs.OAuth;
using Modgud.Application.Services;
using Modgud.Authentication.Applications;
using Modgud.Authorization.Apps;
using Modgud.Authorization.Events;
using Modgud.Domain.OAuth.Common;
using Modgud.Infrastructure.Persistence.Tenancy;
using Modgud.Permissions.Abstractions;

namespace Modgud.Api.Tests.Authorization;

/// <summary>
/// ADR 0027 — an App that requires assignment gets tokens only for users in a group that
/// names it. A client of several Apps gets a token for those that let the user in, without
/// any trace of the others.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class AppAccessTests(SharedPostgresFixture fixture) : IntegrationTestBase(fixture)
{
    private const string RedirectUri = "http://localhost/test-callback";
    private const string Secret = "TestClientSecret_0123456789abcdef";
    private const string BlogApi = "https://blog-api.example.com";
    private const string ShopApi = "https://shop-api.example.com";
    private const string PortalScopes = "openid offline_access roles permissions blog.use shop.use";
    private const string DeviceCodeGrant = "urn:ietf:params:oauth:grant-type:device_code";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Member_of_every_app_gets_a_token_for_every_app()
    {
        var (blog, shop) = await ArrangePortalAsync();
        await RequireAssignmentAsync(blog.Id, shop.Id);
        await AssignAsync("blog", "shop");

        var tokens = await SignInToPortalAsync();

        AssertApps(tokens, blog: true, shop: true);
    }

    [Fact]
    public async Task Member_of_one_app_gets_a_token_without_a_trace_of_the_other()
    {
        var (blog, shop) = await ArrangePortalAsync();
        await RequireAssignmentAsync(blog.Id, shop.Id);
        await AssignAsync("blog");

        var tokens = await SignInToPortalAsync();

        AssertApps(tokens, blog: true, shop: false);
    }

    [Fact]
    public async Task App_that_does_not_require_assignment_stays_open()
    {
        var (blog, _) = await ArrangePortalAsync();
        await RequireAssignmentAsync(blog.Id);

        var tokens = await SignInToPortalAsync();

        AssertApps(tokens, blog: false, shop: true);
    }

    [Fact]
    public async Task Without_any_assignment_the_user_sees_the_refusal_and_the_client_gets_access_denied()
    {
        var (blog, shop) = await ArrangePortalAsync();
        await RequireAssignmentAsync(blog.Id, shop.Id);
        var browser = await SignInAsync();
        var (url, _) = AuthorizeUrl("portal", PortalScopes);

        var refused = await RedirectAsync(browser, url);
        Assert.StartsWith("/access-denied?redirect=", refused);
        Assert.Equal(url, Uri.UnescapeDataString(refused["/access-denied?redirect=".Length..]));

        AssertAccessDenied(await RedirectAsync(browser, url + "&app_access_denied=1"));
        AssertAccessDenied(await RedirectAsync(browser, url + "&prompt=none"));

        // Only this App is closed: the Modgud session itself goes on.
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/account/me", Ct)).StatusCode);
    }

    [Fact]
    public async Task The_refusal_marker_does_nothing_for_a_user_who_may_enter()
    {
        var (blog, shop) = await ArrangePortalAsync();
        await RequireAssignmentAsync(blog.Id, shop.Id);
        await AssignAsync("blog");

        var location = await RedirectAsync(
            await SignInAsync(), AuthorizeUrl("portal", PortalScopes).Url + "&app_access_denied=1");

        Assert.NotNull(System.Web.HttpUtility.ParseQueryString(new Uri(location).Query)["code"]);
    }

    [Fact]
    public async Task Group_for_all_apps_does_not_open_a_restricted_app_not_even_for_a_realm_admin()
    {
        var (blog, shop) = await ArrangePortalAsync();
        await RequireAssignmentAsync(blog.Id, shop.Id);
        await AssignAsync("*");
        await Factory.CreateTestUserWithIdentityAsync(
            firstname: "Realm", lastname: "Admin", acronym: "ra", email: "ra@test.com", isRealmAdmin: true);
        var (url, _) = AuthorizeUrl("portal", PortalScopes);

        Assert.StartsWith("/access-denied", await RedirectAsync(await SignInAsync(), url));
        Assert.StartsWith("/access-denied", await RedirectAsync(await SignInAsync("ra", url), url));
    }

    [Fact]
    public async Task Nested_group_without_roles_opens_the_app()
    {
        var (blog, shop) = await ArrangePortalAsync();
        await RequireAssignmentAsync(blog.Id, shop.Id);
        var inner = await Factory.CreateTestGroupAsync("team", [DefaultUser!.Id], boundTo: []);
        await Factory.CreateTestGroupAsync("blog-users", [inner.Id], boundTo: ["blog"]);

        AssertApps(await SignInToPortalAsync(), blog: true, shop: false);
    }

    [Fact]
    public async Task Request_without_app_scopes_counts_for_the_apps_of_the_client()
    {
        var (blog, shop) = await ArrangePortalAsync();
        await RequireAssignmentAsync(blog.Id, shop.Id);
        var browser = await SignInAsync();

        Assert.StartsWith("/access-denied", await RedirectAsync(browser, AuthorizeUrl("portal", "openid").Url));

        await AssignAsync("shop");
        Assert.Contains("code=", await RedirectAsync(browser, AuthorizeUrl("portal", "openid").Url));
    }

    [Fact]
    public async Task Requested_resources_decide_and_a_refused_one_only_costs_its_own_part()
    {
        var (blog, shop) = await ArrangePortalAsync();
        await RequireAssignmentAsync(blog.Id, shop.Id);
        await AssignAsync("blog");
        var browser = await SignInAsync();

        Assert.StartsWith("/access-denied", await RedirectAsync(
            browser, AuthorizeUrl("portal", PortalScopes, ShopApi).Url));

        var (url, verifier) = AuthorizeUrl("portal", PortalScopes, BlogApi, ShopApi);
        var tokens = await RedeemAsync("portal", await RedirectAsync(browser, url), verifier);
        AssertApps(tokens, blog: true, shop: false);
    }

    [Fact]
    public async Task Consent_asks_only_for_the_apps_that_let_the_user_in_and_completes()
    {
        var (blog, shop) = await ArrangePortalAsync(OAuthConsentTypes.Explicit);
        await RequireAssignmentAsync(blog.Id, shop.Id);
        await AssignAsync("blog");
        var browser = await SignInAsync();
        var (url, verifier) = AuthorizeUrl("portal", PortalScopes);

        var consent = await RedirectAsync(browser, url);
        Assert.StartsWith("/consent?ticket=", consent);
        var ticket = consent["/consent?ticket=".Length..];
        var model = await browser.GetFromJsonAsync<JsonElement>($"/connect/consent?ticket={ticket}", Ct);
        var asked = model.GetProperty("RequestedScopes").EnumerateArray()
            .Select(s => s.GetProperty("Name").GetString()!).ToArray();
        Assert.Contains("blog.use", asked);
        Assert.DoesNotContain("shop.use", asked);

        var decision = await browser.PostAsJsonAsync("/connect/consent",
            new { Ticket = ticket, Approved = true, ApprovedScopes = asked }, Ct);
        Assert.True(decision.IsSuccessStatusCode, await decision.Content.ReadAsStringAsync(Ct));
        var next = (await decision.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("RedirectUrl").GetString()!;

        AssertApps(await RedeemAsync("portal", await RedirectAsync(browser, next), verifier), blog: true, shop: false);
    }

    [Fact]
    public async Task Refresh_loses_an_app_that_closed_and_ends_when_none_is_left()
    {
        var (blog, shop) = await ArrangePortalAsync();
        await AssignAsync("blog");
        var tokens = await SignInToPortalAsync();
        AssertApps(tokens, blog: true, shop: true);

        await RequireAssignmentAsync(shop.Id);
        var narrowed = await RefreshAsync(tokens);
        Assert.Equal(HttpStatusCode.OK, narrowed.Status);
        AssertApps(narrowed.Body, blog: true, shop: false);

        // The chain now only holds the blog; closing that one leaves nothing.
        await UnassignAsync("blog");
        await RequireAssignmentAsync(blog.Id);
        var ended = await RefreshAsync(narrowed.Body);
        Assert.Equal(HttpStatusCode.BadRequest, ended.Status);
        Assert.Equal("invalid_grant", ended.Body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Device_approval_is_refused_and_leaves_the_code_to_an_assigned_user()
    {
        var (blog, shop) = await ArrangePortalAsync();
        await RequireAssignmentAsync(blog.Id, shop.Id);
        await CreateClientAsync("tv", [blog.Id], ["openid", "blog.use"], OAuthConsentTypes.Implicit, [DeviceCodeGrant]);
        await Factory.CreateTestUserWithIdentityAsync("Blog", "Reader", "br", "br@test.com");
        await using (var query = GetTenantedSession())
        {
            var reader = await query.Query<Modgud.Authentication.Domain.ApplicationUser>()
                .FirstAsync(u => u.UserName == "br", Ct);
            await Factory.CreateTestGroupAsync("readers", [reader.Id], boundTo: ["blog"]);
        }

        var device = await PostFormAsync("/connect/device", new()
        {
            ["client_id"] = "tv", ["client_secret"] = Secret, ["scope"] = "openid blog.use",
        });
        Assert.Equal(HttpStatusCode.OK, device.Status);
        var approval = new Dictionary<string, string>
        {
            ["user_code"] = device.Body.GetProperty("user_code").GetString()!,
            ["decision"] = "approve",
        };

        var refused = await (await SignInAsync()).PostAsync("/connect/verify", new FormUrlEncodedContent(approval), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.True((await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("AppAccessDenied").GetBoolean());

        var approved = await (await SignInAsync("br")).PostAsync("/connect/verify", new FormUrlEncodedContent(approval), Ct);
        Assert.True((int)approved.StatusCode < 400, await approved.Content.ReadAsStringAsync(Ct));
        var tokens = await PostFormAsync("/connect/token", new()
        {
            ["grant_type"] = DeviceCodeGrant, ["client_id"] = "tv", ["client_secret"] = Secret,
            ["device_code"] = device.Body.GetProperty("device_code").GetString()!,
        });
        Assert.Equal(HttpStatusCode.OK, tokens.Status);
    }

    // ── Arrange ──────────────────────────────────────────────────────────────

    private async Task<(App Blog, App Shop)> ArrangePortalAsync(string consentType = OAuthConsentTypes.Implicit)
    {
        var blog = await CreateAppAsync("blog", BlogApi);
        var shop = await CreateAppAsync("shop", ShopApi);
        await CreateClientAsync("portal", [blog.Id, shop.Id], [.. PortalScopes.Split(' ')], consentType,
            ["authorization_code", "refresh_token"]);
        return (blog, shop);
    }

    /// <summary>An App with one API and the scope <c>{slug}.use</c> that reaches it.</summary>
    private async Task<App> CreateAppAsync(string slug, string audience)
    {
        using var tenant = TenantContext.Enter(TenantConstants.SystemTenantId);
        using var scope = Factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var id = Guid.NewGuid();
        session.Events.StartStream<App>(id, new AppCreatedEvent(
            Id: id, Slug: slug, DisplayName: slug, Description: null,
            Permissions: [new AppPermission(Guid.NewGuid(), "page", "read", Description: null)], IsSystem: false));
        await session.SaveChangesAsync(Ct);

        var oauth = scope.ServiceProvider.GetRequiredService<OAuthAdminService>();
        var appId = new ShortGuid(id).ToString();
        var api = await oauth.CreateApiAsync(new CreateOAuthApiDto { Name = audience, DisplayName = slug, AppId = appId }, Ct);
        Assert.False(api.IsError, api.IsError ? api.FirstError.Description : null);
        var created = await oauth.CreateScopeAsync(new CreateOAuthScopeDto
        {
            Name = $"{slug}.use", DisplayName = slug, Resources = [audience], AppId = appId,
        }, Ct);
        Assert.False(created.IsError, created.IsError ? created.FirstError.Description : null);
        return (await session.LoadAsync<App>(id, Ct))!;
    }

    private async Task CreateClientAsync(
        string clientId, List<Guid> appIds, List<string> scopes, string consentType, List<string> grants)
    {
        using var tenant = TenantContext.Enter(TenantConstants.SystemTenantId);
        using var scope = Factory.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<OAuthAdminService>().CreateClientAsync(new CreateOAuthClientDto
        {
            ClientId = clientId,
            ClientSecret = Secret,
            ClientType = OAuthClientTypes.Confidential,
            ConsentType = consentType,
            DisplayName = clientId,
            RedirectUris = grants.Contains("authorization_code") ? [RedirectUri] : [],
            PostLogoutRedirectUris = [],
            Scopes = scopes,
            AllowedGrantTypes = grants,
            RequireConsent = consentType == OAuthConsentTypes.Explicit,
            AccessTokenType = AccessTokenType.Jwt,
            AppIds = [.. appIds.Select(id => new ShortGuid(id).ToString())],
        }, Ct);
        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
    }

    private async Task RequireAssignmentAsync(params Guid[] appIds)
    {
        using var tenant = TenantContext.Enter(TenantConstants.SystemTenantId);
        using var scope = Factory.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<IApplicationSettingsService>();
        foreach (var appId in appIds)
        {
            var saved = await settings.PatchAsync(appId, new ApplicationSettingsDto
            {
                Access = new ApplicationAccessDto { RequireAssignment = true },
            }, Ct);
            Assert.True(saved.Value.Access!.RequireAssignment);
        }
    }

    private Task AssignAsync(params string[] boundTo) =>
        Factory.CreateTestGroupAsync("assigned", [DefaultUser!.Id], boundTo: [.. boundTo]);

    private async Task UnassignAsync(string slug)
    {
        await using var session = GetTenantedDocumentSession();
        var groups = await session.Query<Modgud.Authorization.Principals.Group>().Where(g => !g.IsDeleted).ToListAsync(Ct);
        foreach (var group in groups.Where(g => g.BoundTo.Contains(slug)))
            session.Events.Append(group.Id, new GroupDeletedEvent(group.Id));
        await session.SaveChangesAsync(Ct);
    }

    // ── Act ──────────────────────────────────────────────────────────────────

    private Task<HttpClient> SignInAsync(string userName = "tu", string? returnUrl = null) =>
        CreateAuthenticatedClientAsync(userName, DefaultPassword, returnUrl);

    private async Task<JsonElement> SignInToPortalAsync()
    {
        var (url, verifier) = AuthorizeUrl("portal", PortalScopes);
        return await RedeemAsync("portal", await RedirectAsync(await SignInAsync(), url), verifier);
    }

    private static (string Url, string Verifier) AuthorizeUrl(string clientId, string scope, params string[] resources)
    {
        var verifier = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var url = $"/connect/authorize?response_type=code&client_id={clientId}"
            + $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}&scope={Uri.EscapeDataString(scope)}"
            + $"&state=s1&code_challenge={challenge}&code_challenge_method=S256"
            + string.Concat(resources.Select(r => $"&resource={Uri.EscapeDataString(r)}"));
        return (url, verifier);
    }

    private static async Task<string> RedirectAsync(HttpClient browser, string url)
    {
        var response = await browser.GetAsync(url, Ct);
        Assert.True(response.Headers.Location is not null,
            $"Expected a redirect, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        return response.Headers.Location!.ToString();
    }

    private async Task<JsonElement> RedeemAsync(string clientId, string callback, string verifier)
    {
        var code = System.Web.HttpUtility.ParseQueryString(new Uri(callback).Query)["code"];
        Assert.True(code is not null, $"No code in {callback}");
        var (status, body) = await PostFormAsync("/connect/token", new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code!, ["redirect_uri"] = RedirectUri,
            ["client_id"] = clientId, ["client_secret"] = Secret, ["code_verifier"] = verifier,
        });
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        return body;
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> RefreshAsync(JsonElement tokens) =>
        PostFormAsync("/connect/token", new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = "portal", ["client_secret"] = Secret,
            ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!,
        });

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostFormAsync(string path, Dictionary<string, string> form)
    {
        using var client = Factory.CreateClient();
        var response = await client.PostAsync(path, new FormUrlEncodedContent(form), Ct);
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>(Ct));
    }

    // ── Assert ───────────────────────────────────────────────────────────────

    private static void AssertAccessDenied(string location)
    {
        Assert.StartsWith(RedirectUri, location);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(location).Query);
        Assert.Equal("access_denied", query["error"]);
        Assert.Equal("s1", query["state"]);
    }

    /// <summary>The scopes the client is told about, the audience and the permission blocks agree.</summary>
    private static void AssertApps(JsonElement tokens, bool blog, bool shop)
    {
        var scopes = tokens.GetProperty("scope").GetString()!.Split(' ');
        var token = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(tokens.GetProperty("access_token").GetString()!);
        var hasAccess = token.TryGetPayloadValue<JsonElement>("resource_access", out var access);
        foreach (var (scope, audience, expected) in new[] { ("blog.use", BlogApi, blog), ("shop.use", ShopApi, shop) })
        {
            Assert.Equal(expected, scopes.Contains(scope));
            Assert.Equal(expected, token.Audiences.Contains(audience));
            Assert.Equal(expected, hasAccess && access.TryGetProperty(audience, out _));
        }
    }
}
