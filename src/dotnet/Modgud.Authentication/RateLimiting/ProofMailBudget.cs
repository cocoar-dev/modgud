using Microsoft.AspNetCore.Http;
using Modgud.Domain.Realms;
using Modgud.Infrastructure.RateLimiting;

namespace Modgud.Authentication.RateLimiting;

/// <summary>
/// ADR 0019 — the App's budget of outbound proofs (codes, links). Consulted right before
/// a proof is stored and sent; when it returns false the caller sends nothing and answers
/// as usual. Outside an HTTP request, and on endpoints whose policy has no App budget,
/// it allows.
/// </summary>
public interface IProofMailBudget
{
    Task<bool> AllowAsync(ProofMailKind kind, CancellationToken ct = default);
}

public sealed class ProofMailBudget(
    IHttpContextAccessor accessor,
    IRateLimitEvaluator evaluator) : IProofMailBudget
{
    public async Task<bool> AllowAsync(ProofMailKind kind, CancellationToken ct = default)
    {
        var http = accessor.HttpContext;
        if (http is null || AuthCallerContext.From(http) is not { } caller) return true;
        if (http.GetEndpoint()?.Metadata.GetMetadata<AuthRateLimitMetadata>()?.Policy is not { } policy) return true;

        var settings = await AuthRateLimitEndpointFilter.ResolveSettingsAsync(http, caller.ClientId, ct);
        return await evaluator.AllowProofMailAsync(policy, caller, settings, kind, ct);
    }
}
