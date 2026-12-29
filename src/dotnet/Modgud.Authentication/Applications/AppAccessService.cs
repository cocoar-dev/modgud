using Marten;
using Modgud.Authorization.Apps;
using Modgud.Authorization.Services;
using Modgud.Domain.Applications;
using Modgud.Domain.OAuth.Apis;
using Modgud.Domain.OAuth.Applications;
using Modgud.Domain.OAuth.Scopes;

namespace Modgud.Authentication.Applications;

/// <summary>
/// ADR 0027 — which Apps of a token request the user may enter. <see cref="IsDenied"/>
/// means none of the requested Apps lets them in, so no token is issued. Otherwise the
/// token is issued without everything that belongs to <see cref="DeniedAppIds"/>.
/// </summary>
public sealed record AppAccessDecision(
    bool IsDenied,
    IReadOnlySet<Guid> DeniedAppIds,
    IReadOnlySet<string> DeniedScopes,
    IReadOnlySet<string> DeniedAudiences)
{
    public static AppAccessDecision Unrestricted { get; } = new(
        false, new HashSet<Guid>(), new HashSet<string>(), new HashSet<string>());

    public IEnumerable<string> WithoutDeniedScopes(IEnumerable<string> scopes) =>
        scopes.Where(s => !DeniedScopes.Contains(s));

    public IEnumerable<string> WithoutDeniedAudiences(IEnumerable<string> audiences) =>
        audiences.Where(a => !DeniedAudiences.Contains(a));
}

public interface IAppAccessService
{
    /// <summary>
    /// Evaluates the Apps a token request is for: those of the requested
    /// <paramref name="resources"/>, else those of the requested <paramref name="scopes"/>
    /// (their own App and the Apps of the APIs they reach), else every App the client is
    /// linked to. An App that does not require assignment lets everyone in.
    /// </summary>
    Task<AppAccessDecision> EvaluateAsync(
        Guid userId,
        IReadOnlyCollection<Guid> sessionGroupIds,
        string? clientId,
        IEnumerable<string> scopes,
        IEnumerable<string> resources,
        CancellationToken ct = default);
}

public sealed class AppAccessService(
    IDocumentSession session,
    IPermissionService permissionService) : IAppAccessService
{
    public async Task<AppAccessDecision> EvaluateAsync(
        Guid userId,
        IReadOnlyCollection<Guid> sessionGroupIds,
        string? clientId,
        IEnumerable<string> scopes,
        IEnumerable<string> resources,
        CancellationToken ct = default)
    {
        // The common realm has no restricted App; it pays for this one query only.
        var restrictedAppIds = (await session.Query<ApplicationSettings>()
                .Where(s => s.Access!.RequireAssignment)
                .Select(s => s.Id)
                .ToListAsync(ct))
            .ToHashSet();
        if (restrictedAppIds.Count == 0) return AppAccessDecision.Unrestricted;

        var requested = await RequestedAppsAsync(clientId, scopes, resources, ct);

        // Only a group that names the App opens it. The "*" binding is about where a
        // group's roles are active, not about who belongs to an App.
        var assignedSlugs = (await permissionService.GetUserGroupsAsync(userId, sessionGroupIds, ct))
            .SelectMany(g => g.BoundTo)
            .ToHashSet(StringComparer.Ordinal);
        var restrictedApps = await session.Query<App>()
            .Where(a => a.Id.IsOneOf(restrictedAppIds.ToArray()) && !a.IsDeleted)
            .ToListAsync(ct);
        var openedAppIds = restrictedApps.Where(a => assignedSlugs.Contains(a.Slug)).Select(a => a.Id);
        var denied = restrictedAppIds.Except(openedAppIds).ToHashSet();
        if (denied.Count == 0) return AppAccessDecision.Unrestricted;

        var deniedIds = denied.Select(id => (Guid?)id).ToArray();
        var deniedScopes = await session.Query<OAuthScopeState>()
            .Where(s => s.AppId.IsOneOf(deniedIds) && !s.IsDeleted)
            .Select(s => s.Name)
            .ToListAsync(ct);
        var deniedAudiences = await session.Query<OAuthApiState>()
            .Where(a => a.AppId.IsOneOf(deniedIds) && !a.IsDeleted)
            .Select(a => a.Name)
            .ToListAsync(ct);

        return new AppAccessDecision(
            requested.Count > 0 && requested.IsSubsetOf(denied),
            denied,
            deniedScopes.ToHashSet(StringComparer.Ordinal),
            deniedAudiences.ToHashSet(StringComparer.Ordinal));
    }

    private async Task<HashSet<Guid>> RequestedAppsAsync(
        string? clientId, IEnumerable<string> scopes, IEnumerable<string> resources, CancellationToken ct)
    {
        var audiences = resources.ToList();
        var appIds = new HashSet<Guid>();
        if (audiences.Count == 0)
        {
            var names = scopes.ToArray();
            var states = await session.Query<OAuthScopeState>()
                .Where(s => s.Name.IsOneOf(names) && !s.IsDeleted)
                .ToListAsync(ct);
            appIds.UnionWith(states.Where(s => s.AppId.HasValue).Select(s => s.AppId!.Value));
            audiences = states.SelectMany(s => s.Resources).Distinct(StringComparer.Ordinal).ToList();
        }

        if (audiences.Count > 0)
        {
            var apis = await session.Query<OAuthApiState>()
                .Where(a => a.Name.IsOneOf(audiences.ToArray()) && !a.IsDeleted)
                .ToListAsync(ct);
            appIds.UnionWith(apis.Where(a => a.AppId.HasValue).Select(a => a.AppId!.Value));
        }

        if (appIds.Count == 0 && !string.IsNullOrEmpty(clientId))
        {
            var client = await session.Query<OAuthApplicationState>()
                .FirstOrDefaultAsync(c => c.ClientId == clientId && !c.IsDeleted, ct);
            if (client is not null) appIds.UnionWith(client.AppIds);
        }

        return appIds;
    }
}
