using System.Net;
using System.Text.Json;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Modgud.Api.Tests.Infrastructure;
using Modgud.Domain.Applications;
using Modgud.Domain.OAuth.Common;
using Modgud.Infrastructure.OpenIddict;

namespace Modgud.Api.Tests.Authorization;

public partial class CocoarNativeGrantFlowTests
{
    /// <summary>ADR 0027 — a proven factor is not enough for an App that requires assignment.</summary>
    [Fact]
    public async Task Otp_Grant_RefusesAUserWhoIsNotAssignedToTheApp()
    {
        await EnableNativeGrantsAsync();
        var appId = await SeedNativeClientAsync("native-closed-app");
        using (var scope = NewSystemTenantScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(new ApplicationSettings
            {
                Id = appId,
                CreatedAt = DateTimeOffset.UtcNow,
                Access = new ApplicationAccess { RequireAssignment = true },
            });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var (refused, error) = await RedeemOtpAsync(await RequestNativeOtpCodeAsync());
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Equal("access_denied", error);

        await Factory.CreateTestGroupAsync("app-users", [DefaultUser!.Id], boundTo: ["native-closed-app-catalog"]);
        var (accepted, _) = await RedeemOtpAsync(await IssueNativeOtpViaServiceAsync(DefaultUser.Id));
        Assert.Equal(HttpStatusCode.OK, accepted);

        async Task<(HttpStatusCode, string?)> RedeemOtpAsync(string code)
        {
            using var response = await PostTokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = CocoarGrantTypes.Otp,
                ["client_id"] = "native-closed-app",
                ["client_secret"] = "native-closed-app-secret",
                ["username"] = TestEmail,
                ["otp_code"] = code,
                ["scope"] = "openid",
            });
            using var json = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            return (response.StatusCode, json.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null);
        }
    }
}
