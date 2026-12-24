using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Modgud.Domain.Realms;
using Modgud.Infrastructure.RateLimiting;

namespace Modgud.Tests.Unit.Infrastructure;

/// <summary>ADR 0019 — callers that share an App or a client id must not be able to spend
/// each other's budget.</summary>
public class RateLimitSharedBudgetTests
{
    private static RateLimitEvaluator Build() =>
        new(new InMemoryRateLimitStore(), NullLogger<RateLimitEvaluator>.Instance);

    private static AuthCallerContext Caller(string source, Guid? app = null, string? clientId = null) => new()
    {
        RealmSlug = "acme",
        ApplicationId = app,
        ClientId = clientId,
        ClientIsConfidential = clientId is not null,
        RemoteAddress = IPAddress.Parse("198.51.100.1"),
        SourceKey = source,
    };

    [Theory]
    [InlineData(AuthRateLimitPolicy.NativeOtp)]
    [InlineData(AuthRateLimitPolicy.SelfRegistration)]
    [InlineData(AuthRateLimitPolicy.MagicLink)]
    [InlineData(AuthRateLimitPolicy.PasswordReset)]
    [InlineData(AuthRateLimitPolicy.EmailVerification)]
    public async Task Requests_that_send_no_mail_leave_the_app_budget_alone(AuthRateLimitPolicy policy)
    {
        var sut = Build();
        var ct = TestContext.Current.CancellationToken;
        var app = Guid.NewGuid();
        for (var i = 0; i < 3100; i++)
            await sut.EvaluateAsync(policy, Caller($"10.0.{i % 50}.1", app), null, $"u{i}@nowhere.example", null, ct);

        var anonymous = await sut.EvaluateAsync(policy, Caller("203.0.113.1", app), null, "a@x.test", null, ct);
        var client = await sut.EvaluateAsync(policy, Caller("203.0.113.2", app, "bff"), null, "b@x.test", null, ct);

        Assert.Equal(RateLimitOutcome.Allow, anonymous.Outcome);
        Assert.Equal(RateLimitOutcome.Allow, client.Outcome);
    }

    [Fact]
    public async Task A_claimed_public_client_id_is_counted_per_source()
    {
        var sut = Build();
        var ct = TestContext.Current.CancellationToken;
        RateLimitDecision last = null!;
        for (var i = 0; i < 100; i++)
            last = await sut.EvaluateAsync(AuthRateLimitPolicy.OAuthToken, Caller("10.0.0.1"), null, null, "app-ios", ct);
        Assert.Equal(RateLimitDimension.Client, last.Dimension);

        var device = await sut.EvaluateAsync(AuthRateLimitPolicy.OAuthToken, Caller("10.0.0.2"), null, null, "app-ios", ct);
        Assert.Equal(RateLimitOutcome.Allow, device.Outcome);
    }

    [Fact]
    public async Task Claiming_a_confidential_client_id_does_not_charge_the_authenticated_client()
    {
        var sut = Build();
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 100; i++)
            await sut.EvaluateAsync(AuthRateLimitPolicy.OAuthToken, Caller("10.0.0.1"), null, null, "bff", ct);

        var client = await sut.EvaluateAsync(AuthRateLimitPolicy.OAuthToken, Caller("10.0.0.2", clientId: "bff"), null, null, "bff", ct);
        Assert.Equal(RateLimitOutcome.Allow, client.Outcome);
    }

    [Fact]
    public async Task Sent_proofs_are_bounded_per_app_and_the_budgets_are_separate()
    {
        var sut = Build();
        var ct = TestContext.Current.CancellationToken;
        var app = Guid.NewGuid();
        var settings = AppLimit(2);
        Task<bool> Send(AuthCallerContext caller, ProofMailKind kind) =>
            sut.AllowProofMailAsync(AuthRateLimitPolicy.NativeOtp, caller, settings, kind, ct);

        Assert.True(await Send(Caller("10.0.0.1", app), ProofMailKind.SignUp));
        Assert.True(await Send(Caller("10.0.0.2", app), ProofMailKind.SignUp));
        Assert.False(await Send(Caller("10.0.0.3", app), ProofMailKind.SignUp));

        // Existing accounts, authenticated clients and other Apps keep theirs.
        Assert.True(await Send(Caller("10.0.0.3", app), ProofMailKind.Account));
        Assert.True(await Send(Caller("10.0.0.3", app, "bff"), ProofMailKind.SignUp));
        Assert.True(await Send(Caller("10.0.0.3", app, "bff"), ProofMailKind.Account));
        Assert.True(await Send(Caller("10.0.0.3"), ProofMailKind.SignUp));

        // The clients of one App share its budget.
        Assert.True(await Send(Caller("10.0.0.3", app, "other"), ProofMailKind.Account));
        Assert.False(await Send(Caller("10.0.0.3", app, "bff"), ProofMailKind.Account));
    }

    [Fact]
    public async Task An_exhausted_app_budget_is_ignored_in_log_only_mode_and_applies_to_allowlisted_sources()
    {
        var sut = Build();
        var ct = TestContext.Current.CancellationToken;
        var office = Caller("10.0.0.1") with { SourceAllowlisted = true };
        var logOnly = AppLimit(1) with { Mode = RateLimitEnforcementMode.LogOnly };

        Assert.True(await sut.AllowProofMailAsync(AuthRateLimitPolicy.NativeOtp, office, logOnly, ProofMailKind.Account, ct));
        Assert.True(await sut.AllowProofMailAsync(AuthRateLimitPolicy.NativeOtp, office, logOnly, ProofMailKind.Account, ct));
        Assert.False(await sut.AllowProofMailAsync(AuthRateLimitPolicy.NativeOtp, office, AppLimit(1), ProofMailKind.Account, ct));
    }

    private static AuthRateLimitSettings AppLimit(int limit) => new()
    {
        Mode = RateLimitEnforcementMode.Enforce,
        Policies = new Dictionary<string, PolicyLimits>
        {
            [AuthRateLimitDefaults.PolicyName(AuthRateLimitPolicy.NativeOtp)] = new() { App = RateLimitRule.Fixed(limit, 60) },
        },
    };
}
