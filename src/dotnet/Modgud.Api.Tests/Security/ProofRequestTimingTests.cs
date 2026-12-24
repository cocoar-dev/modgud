using System.Net;
using System.Net.Http.Json;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Modgud.Api.Tests.Infrastructure;
using Modgud.Domain.Realms;
using Modgud.Infrastructure.Email;
using RealmSettingsDocument = Modgud.Domain.RealmSettings.RealmSettings;

namespace Modgud.Api.Tests.Security;

/// <summary>The answer to a request for a code or link leaves before the mail does, so
/// neither a slow nor a failing mail server shows in it.</summary>
[Collection(IntegrationTestCollection.Name)]
public class ProofRequestTimingTests(SharedPostgresFixture fixture) : IntegrationTestBase(fixture)
{
    [Theory]
    [InlineData("/api/account/native/otp/request", "Email", false)]
    [InlineData("/api/account/magic-link/request", "Email", false)]
    [InlineData("/api/account/forgot-password", "UserName", false)]
    [InlineData("/api/account/native/otp/request", "Email", true)]
    [InlineData("/api/account/magic-link/request", "Email", true)]
    [InlineData("/api/account/forgot-password", "UserName", true)]
    public async Task The_answer_does_not_depend_on_the_mail_server(string endpoint, string field, bool failing)
    {
        var ct = TestContext.Current.CancellationToken;
        var known = $"timing-{Guid.NewGuid():N}@example.test";
        await Factory.CreateTestUserWithIdentityAsync(acronym: "timing", email: known, isRealmAdmin: false);
        using (var session = GetTenantedDocumentSession())
        {
            session.Store(new RealmSettingsDocument { NativeGrants = new NativeGrantSettings { Enabled = true } });
            await session.SaveChangesAsync(ct);
        }
        var mails = Factory.Services.GetRequiredService<InMemoryEmailService>();
        mails.Clear();
        var mailServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Factory.EmailFaults.HoldUntil = mailServer.Task;
        try
        {
            Task<HttpResponseMessage> Ask(string address) => Client
                .PostAsJsonAsync(endpoint, new Dictionary<string, string> { [field] = address }, ct)
                .WaitAsync(TimeSpan.FromSeconds(15), ct);

            // The mail server does not answer; both responses arrive all the same.
            var forKnown = await Ask(known);
            var forUnknown = await Ask($"nobody-{Guid.NewGuid():N}@example.test");
            Assert.Null(mails.GetLastEmailTo(known));

            Assert.Equal(HttpStatusCode.OK, forKnown.StatusCode);
            Assert.Equal(HttpStatusCode.OK, forUnknown.StatusCode);
            Assert.Equal(await forUnknown.Content.ReadAsStringAsync(ct), await forKnown.Content.ReadAsStringAsync(ct));
        }
        finally
        {
            if (failing) mailServer.SetException(new InvalidOperationException("mail server unavailable"));
            else mailServer.SetResult();
        }

        await WaitForQueuedMailsAsync();
        Assert.Equal(failing, mails.GetLastEmailTo(known) is null);
    }
}
