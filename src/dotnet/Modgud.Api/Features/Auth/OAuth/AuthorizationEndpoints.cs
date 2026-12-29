using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Helper;
using Modgud.Api.Features.Auth.PositionTerminals;
using Modgud.Api.Features.Auth.Staffing;
using Modgud.Application.Dcr;
using Modgud.Authentication.Applications;
using Modgud.Authentication.Sessions;
using Modgud.Authentication.Domain;
using Modgud.Authentication.Identity;
using Modgud.Authorization.Apps;
using Modgud.Authorization.Principals;
using Modgud.Authorization.Services;
using Modgud.Domain.PositionTerminals;
using Modgud.Domain.PositionTerminals.Contracts.V1;
using Modgud.Domain.OAuth.Apis;
using Modgud.Domain.OAuth.Storage;
using Modgud.Permissions;
using Modgud.Permissions.Abstractions;
using Modgud.Domain.OAuth.Applications;
using Modgud.Domain.OAuth.Common;
using Modgud.Domain.OAuth.Consent;
using Modgud.Domain.OAuth.Scopes;
using Modgud.Domain.Realms;
using Modgud.Infrastructure.Audit;
using Modgud.Infrastructure.OpenIddict;
using Modgud.Infrastructure.OpenIddict.Cimd;
using Modgud.Infrastructure.OpenIddict.Dpop;
using Modgud.Infrastructure.PositionTerminals;
using Modgud.Infrastructure.Persistence.Tenancy;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Marten;
using RealmSettingsDoc = Modgud.Domain.RealmSettings.RealmSettings;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using Modgud.Authentication.RateLimiting;
using Modgud.Authentication.SignIn;

namespace Modgud.Api.Features.Auth.OAuth;

/// <summary>
/// Minimal-API endpoints for the OpenIddict server: authorize, token, userinfo,
/// logout. Role + permission and custom-claim injection are fully wired:
/// <see cref="CreateClaimsPrincipalAsync"/> builds the principal and per-audience
/// <c>resource_access</c> block via <see cref="IPermissionService"/>, then stamps
/// claim destinations with <c>SetDestinations</c>.
/// </summary>
public static class AuthorizationEndpoints
{
    public static WebApplication MapAuthorizationEndpoints(this WebApplication app, string pathBase = "connect")
    {
        var group = app.MapGroup($"~/{pathBase}").WithTags("OpenIddict");

        // Authorization endpoint — entry point of the auth-code flow.
        group.MapMethods("authorize", new[] { "GET", "POST" }, AuthorizeAsync)
            .WithName("OAuth_Authorize")
            .DisableAntiforgery();

        // Token endpoint — code/refresh/client_credentials/device exchange.
        group.MapPost("token", ExchangeAsync)
            .WithName("OAuth_Token")
            .DisableAntiforgery()
            // RATE-01 — partition by client_id (60 req/min sliding window).
            // ADR 0019 — per claimed client_id (confidential clients authenticate, public
            // ones at least separate) and per source; both token buckets.
            .RequireAuthRateLimit(AuthRateLimitPolicy.OAuthToken,
                client: ctx => AuthRateLimitEndpointExtensions.FormField(ctx.HttpContext, "client_id"));

        // UserInfo endpoint — claims for the authenticated subject.
        group.MapMethods("userinfo", new[] { "GET", "POST" }, UserinfoAsync)
            .WithName("OAuth_UserInfo")
            .RequireAuthorization(new Microsoft.AspNetCore.Authorization.AuthorizeAttribute
            {
                AuthenticationSchemes = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme
            });

        // Logout / end-session endpoint.
        group.MapMethods("logout", new[] { "GET", "POST" }, LogoutAsync)
            .WithName("OAuth_Logout");

        return app;
    }

    private const string PromptLoginMarker = "modgud_login_after";
    private const string PromptLoginMarkerPurpose = "Modgud.Authorize.PromptLogin.v1";
    private static readonly TimeSpan PromptLoginMarkerLifetime = TimeSpan.FromMinutes(30);

    /// <summary>EG-02 — true when the request carries a valid prompt=login marker and the
    /// session proved a sign-in factor at or after the time it records.</summary>
    private static bool PromptLoginSatisfied(
        HttpContext httpContext, ITimeLimitedDataProtector protector, ClaimsPrincipal? principal)
    {
        var raw = httpContext.Request.Query[PromptLoginMarker].ToString();
        if (string.IsNullOrEmpty(raw)) return false;
        try
        {
            var issuedAt = DateTimeOffset.FromUnixTimeSeconds(
                long.Parse(protector.Unprotect(raw), NumberStyles.None, CultureInfo.InvariantCulture));
            return SignInAssurance.ReadFactors(principal).Values.Any(provenAt => provenAt >= issuedAt);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or OverflowException)
        {
            return false;
        }
    }

    private static async Task<IResult> AuthorizeAsync(
        HttpContext httpContext,
        IOpenIddictApplicationManager applicationManager,
        IOpenIddictAuthorizationManager authorizationManager,
        IOpenIddictScopeManager scopeManager,
        UserManager<ApplicationUser> userManager,
        CimdClientResolver cimdResolver,
        IDocumentSession session)
    {
        var request = httpContext.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");

        // ADR-0011 — first-signal-consistency: if we entered on an Application
        // subdomain, the client must belong to that App (or be realm-wide).
        // Runs first so a cross-app client is rejected before any other work.
        var consistencyError = await ValidateFirstSignalConsistencyAsync(
            httpContext, request.ClientId, session, cimdResolver, httpContext.RequestAborted);
        if (consistencyError is not null) return consistencyError;

        // Stufe-3 scope restriction: an app-scoped scope (Scope.AppId != null)
        // can only be requested by a client linked to the same App. Standard
        // OIDC scopes (openid/email/profile/roles/offline_access) are seeded
        // with AppId=null and therefore always pass.
        var scopeError = await ValidateScopeRestrictionAsync(
            request.ClientId, request.GetScopes(), session, cimdResolver, httpContext.RequestAborted);
        if (scopeError is not null) return scopeError;

        var authResult = await httpContext.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        var needsLogin = !authResult.Succeeded;

        // EG-07 — max_age is measured from when the user last authenticated: the latest proven
        // factor, the same time the tokens carry as auth_time. The cookie's IssuedUtc moves with every
        // sliding renewal and security-stamp refresh, so a sign-in proven long ago passed it. A cookie
        // without recorded factors (from before they were recorded) keeps the old measure.
        if (authResult.Succeeded && request.MaxAge != null)
        {
            var factors = SignInAssurance.ReadFactors(authResult.Principal);
            DateTimeOffset? authenticatedAt = factors.Count > 0 ? factors.Values.Max() : authResult.Properties?.IssuedUtc;
            if (authenticatedAt is { } at && DateTimeOffset.UtcNow - at > TimeSpan.FromSeconds(request.MaxAge.Value))
                needsLogin = true;
        }

        // EG-02 — prompt=login asks for a fresh sign-in, once. The return URL used to repeat
        // the unchanged query, so the re-entry after a successful sign-in challenged again
        // forever. The first pass now stamps a protected, time-limited marker onto the
        // return URL; the re-entry is satisfied by a sign-in factor proven after it. The
        // session that existed before the prompt is not (merely visiting the login page
        // does not do), and a pushed request (PAR) works the same since nothing in the
        // original request is rewritten.
        string? promptLoginReturnUrl = null;
        if (!string.IsNullOrEmpty(request.Prompt) && request.Prompt.Contains("login", StringComparison.OrdinalIgnoreCase))
        {
            var protector = httpContext.RequestServices.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector(PromptLoginMarkerPurpose).ToTimeLimitedDataProtector();
            if (!(authResult.Succeeded && PromptLoginSatisfied(httpContext, protector, authResult.Principal)))
            {
                needsLogin = true;
                var marker = protector.Protect(
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                    PromptLoginMarkerLifetime);
                promptLoginReturnUrl = httpContext.Request.PathBase + httpContext.Request.Path + QueryString.Create(
                    httpContext.Request.Query
                        .Where(q => !string.Equals(q.Key, PromptLoginMarker, StringComparison.Ordinal))
                        .SelectMany(q => q.Value.Select(v => new KeyValuePair<string, string?>(q.Key, v)))
                        .Append(new KeyValuePair<string, string?>(PromptLoginMarker, marker)));
            }
        }

        // ADR 0025 §8 — a native sign-in continues in the browser: the App starts its
        // authorization request with the mfa_token its native grant answered with. The
        // factors it proved become a partial sign-in, and the login page asks only for
        // what is missing before this request resumes (without the token).
        if (!authResult.Succeeded && request.GetParameter("mfa_token") is { } mfaTokenParameter)
        {
            var continuation = await httpContext.RequestServices.GetRequiredService<IMfaContinuationService>()
                .RedeemAsync((string?)mfaTokenParameter, request.ClientId, httpContext.RequestAborted);
            var continuedUser = continuation is null ? null : await userManager.FindByIdAsync(continuation.UserId.ToString());
            if (continuation is null || continuedUser is null || !continuedUser.IsActive || continuedUser.IsDeleted)
                return Results.Forbid(
                    new AuthenticationProperties(new Dictionary<string, string?>
                    {
                        [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidRequest,
                        [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The mfa_token is invalid or expired.",
                    }),
                    new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });

            var resumeUrl = httpContext.Request.PathBase + httpContext.Request.Path + QueryString.Create(
                httpContext.Request.Query
                    .Where(q => !string.Equals(q.Key, "mfa_token", StringComparison.Ordinal))
                    .SelectMany(q => q.Value.Select(v => new KeyValuePair<string, string?>(q.Key, v))));
            var continuationRequirements = httpContext.RequestServices.GetRequiredService<ISignInRequirementService>();
            var continuationTarget = await continuationRequirements.ResolveTargetAsync(
                request.ClientId, request.GetResources(), httpContext.RequestAborted);
            var continuationDecision = await continuationRequirements.EvaluateAsync(
                continuedUser, continuationTarget, continuation.Factors, SignInSurface.Web,
                startSetupGrace: false, httpContext.RequestAborted);
            await SignInAssurance.SignInPartialAsync(httpContext, continuedUser.Id, continuation.Factors);
            var methods = string.Join(',', continuationDecision.SecondFactors);
            return Results.Redirect($"/login?redirect={Uri.EscapeDataString(resumeUrl)}&mfa={Uri.EscapeDataString(methods)}");
        }

        if (needsLogin)
        {
            return Results.Challenge(
                new AuthenticationProperties
                {
                    RedirectUri = promptLoginReturnUrl
                                  ?? httpContext.Request.PathBase + httpContext.Request.Path + httpContext.Request.QueryString,
                },
                new[] { IdentityConstants.ApplicationScheme });
        }

        var application = await applicationManager.FindByClientIdAsync(request.ClientId!)
            ?? throw new InvalidOperationException("Details concerning the calling client application cannot be found.");

        // OAUTH-14 — refuse to issue a code for a disabled client even if its
        // record still exists. Otherwise an admin "disable" would be effectively
        // ignored until the client was deleted entirely.
        if (!await IsApplicationEnabledAsync(applicationManager, application))
        {
            return Results.Forbid(
                new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.UnauthorizedClient,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The OAuth client is disabled.",
                }),
                new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
        }

        // OAUTH-14 — also refuse if any of the requested scopes is itself
        // marked Enabled=false at the realm level. Defence in depth:
        // ValidateScopeRestrictionAsync already filters scope→app linkage
        // but doesn't read the per-scope enabled flag.
        var scopeError2 = await ValidateScopesEnabledAsync(request.GetScopes(), session);
        if (scopeError2 is not null) return scopeError2;

        var user = await userManager.GetUserAsync(authResult.Principal!);
        if (user is null)
        {
            return Results.Challenge(
                new AuthenticationProperties { RedirectUri = httpContext.Request.PathBase + httpContext.Request.Path + httpContext.Request.QueryString },
                new[] { IdentityConstants.ApplicationScheme });
        }

        if (!user.IsActive || user.IsDeleted)
        {
            return Results.Forbid(
                new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.AccessDenied,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The user account has been deactivated.",
                }),
                new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
        }

        // ADR 0027 — an App can be closed to users who are not assigned to it. Decided
        // before the second factor: nobody sets one up for an App they may not enter.
        // Below, the request only counts for the Apps that let the user in.
        var appAccess = await EvaluateAppAccessAsync(
            httpContext, user.Id, authResult.Principal, request.ClientId, request.GetScopes(), request.GetResources());
        if (appAccess.IsDenied)
        {
            var returnsToClient = httpContext.Request.Query.ContainsKey(AppAccessReturnMarker);
            if (!returnsToClient) RecordAppAccessDenied(httpContext, user.Id, request.ClientId, "authorize");

            // The page explains the refusal; leaving it (or prompt=none, which may show
            // nothing) hands the error to the client.
            if (returnsToClient || request.HasPromptValue(PromptValues.None))
                return Results.Forbid(
                    new AuthenticationProperties(new Dictionary<string, string?>
                    {
                        [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.AccessDenied,
                        [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = AppAccessDeniedDescription,
                    }),
                    new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });

            var deniedUrl = httpContext.Request.PathBase + httpContext.Request.Path + httpContext.Request.QueryString;
            return Results.Redirect($"/access-denied?redirect={Uri.EscapeDataString(deniedUrl)}");
        }
        DropDeniedResources(request, appAccess);
        var requestedScopes = appAccess.WithoutDeniedScopes(request.GetScopes()).ToImmutableArray();

        // ADR 0025 — the session must reach what the target App requires: the
        // client's App, or for a realm-wide client (DCR/CIMD, e.g. an MCP client) the
        // App of the requested resource. Never the Host. Below it, the login page asks
        // only for the missing factor (or the setup of one) and comes back here.
        var signInRequirements = httpContext.RequestServices.GetRequiredService<ISignInRequirementService>();
        var signInTarget = await signInRequirements.ResolveTargetAsync(
            request.ClientId, request.GetResources(), httpContext.RequestAborted);
        var signInDecision = await signInRequirements.EvaluateAsync(
            user, signInTarget, SignInAssurance.ReadFactors(authResult.Principal), SignInSurface.Web,
            startSetupGrace: true, httpContext.RequestAborted);
        if (!signInDecision.IsSatisfied)
        {
            if (!string.IsNullOrEmpty(request.Prompt) && request.Prompt.Contains("none", StringComparison.OrdinalIgnoreCase))
                return Results.Forbid(
                    new AuthenticationProperties(new Dictionary<string, string?>
                    {
                        [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InteractionRequired,
                        [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                            "The application requires a second factor for this session.",
                    }),
                    new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });

            var authorizeUrl = httpContext.Request.PathBase + httpContext.Request.Path + httpContext.Request.QueryString;
            return Results.Redirect($"/login?stepup=1&redirect={Uri.EscapeDataString(authorizeUrl)}");
        }

        // Consent-deny re-entry: /connect/consent redirects a DENIED decision
        // back here with ?deny_ticket={id} so OpenIddict emits the RFC 6749
        // access_denied error to the client's redirect_uri honoring its
        // response_mode + RFC 9207 iss — symmetric with the approve path, which
        // re-enters authorize to complete the grant. We require a genuine denied,
        // subject-bound ticket before acting; a forged/mismatched deny_ticket
        // falls through to the normal flow (re-prompts consent), leaking nothing.
        if ((string?)request.GetParameter("deny_ticket") is { Length: > 0 } denyTicketRaw
            && Guid.TryParseExact(denyTicketRaw, "N", out var denyTicketId))
        {
            var deniedTicket = await session.LoadAsync<ConsentTicket>(denyTicketId);
            if (deniedTicket is { DeniedAt: not null } && deniedTicket.Subject == user.Id)
            {
                return Results.Forbid(
                    new AuthenticationProperties(new Dictionary<string, string?>
                    {
                        [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.AccessDenied,
                        [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The user denied the authorization request.",
                    }),
                    new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
            }
        }

        var subject = user.Id.ToString();
        var clientPk = await applicationManager.GetIdAsync(application) ?? string.Empty;

        // Post-consent re-entry: the approved ticket carries the scopes the
        // user kept. From here on the grant is about those, not about the
        // request's full list — otherwise unticking one optional scope finds
        // no matching authorization below and loops back to /consent forever.
        var approvedScopes = await TryRedeemConsentTicketAsync(
            httpContext, request, requestedScopes, user.Id, session);
        var grantScopes = approvedScopes?.ToImmutableArray() ?? requestedScopes;

        var authorizations = await authorizationManager.FindAsync(
            subject: subject,
            client: clientPk,
            status: Statuses.Valid,
            type: AuthorizationTypes.Permanent,
            scopes: grantScopes).ToListAsync();

        var consentType = await applicationManager.GetConsentTypeAsync(application);

        // A remembered authorization skips the consent screen only for clients
        // that allow it: an admin client by its AllowRememberConsent flag, a
        // dynamic (DCR/CIMD) client when its identity is assured — see
        // DynamicClientConsent (RFC 8252 §8.6). Otherwise every fresh authorize
        // shows the screen again. The authorization itself is still REUSED, so
        // the grant's `oi_au_id` stays stable across re-consents. The
        // post-consent re-entry gets through on its redeemed ticket instead.
        var skipConsent = consentType == ConsentTypes.Implicit
            || approvedScopes is not null
            || (authorizations.Count != 0
                && await AllowsRememberConsentAsync(applicationManager, application, request.RedirectUri));

        if (skipConsent)
        {
            var principal = await CreateClaimsPrincipalAsync(
                user, request, scopeManager, userManager: userManager,
                scopeOverrides: grantScopes,
                cookiePrincipal: authResult.Principal);
            DropDeniedApps(principal, appAccess);

            var authorization = authorizations.LastOrDefault();
            authorization ??= await authorizationManager.CreateAsync(
                principal: principal,
                subject: subject,
                client: clientPk,
                type: AuthorizationTypes.Permanent,
                scopes: principal.GetScopes());

            principal.SetAuthorizationId(await authorizationManager.GetIdAsync(authorization));

            return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        }

        if (!string.IsNullOrEmpty(request.Prompt) && request.Prompt.Contains("none", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Forbid(
                new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.ConsentRequired,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "Interactive user consent is required.",
                }),
                new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
        }

        // Explicit consent flow — bounce to the SPA consent page with a
        // server-side ticket id rather than a reflected returnUrl.
        //
        // Earlier shape (OAUTH-08 + OAUTH-02 + OAUTH-03): redirect carried
        // the raw authorize URL as ?returnUrl=…, the SPA round-tripped it,
        // the consent endpoint parsed client_id + scopes back out and
        // trusted whatever ApprovedScopes were submitted. Three things
        // wrong with that — open-redirect surface, scope-expansion via
        // form-payload tampering, and no subject binding so an attacker
        // could cross-site-POST consent decisions on behalf of a victim.
        //
        // Now we persist the request shape to a ConsentTicket bound to
        // the current user, hand the SPA only the ticket id, and let the
        // consent endpoint reconstruct everything server-side.
        var ticket = new ConsentTicket
        {
            Id = Guid.CreateVersion7(),
            Subject = user.Id,
            ClientId = request.ClientId!,
            RequestedScopes = requestedScopes.ToArray(),
            AuthorizeRequestQuery = WithoutTicketMarkers(httpContext.Request.Query),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        };
        session.Store(ticket);
        await session.SaveChangesAsync();

        return Results.Redirect($"/consent?ticket={ticket.Id:N}");
    }

    // ── ADR 0027: entry to an App ─────────────────────────────────────────────

    /// <summary>Appended by the access-denied page to the authorize URL it was given: the
    /// user has seen the refusal, the client gets the error. It grants nothing, so it needs
    /// no protection, and it is ignored unless the refusal still stands.</summary>
    private const string AppAccessReturnMarker = "app_access_denied";

    internal const string AppAccessDeniedDescription = "The user is not assigned to this application.";

    internal static Task<AppAccessDecision> EvaluateAppAccessAsync(
        HttpContext httpContext,
        Guid userId,
        ClaimsPrincipal? source,
        string? clientId,
        IEnumerable<string> scopes,
        IEnumerable<string> resources) =>
        httpContext.RequestServices.GetRequiredService<IAppAccessService>().EvaluateAsync(
            userId, source is null ? [] : ReadSessionGroupIds(source),
            clientId, scopes, resources, httpContext.RequestAborted);

    /// <summary>The APIs of Apps that refused the user leave the token's audience with
    /// their scopes, so a resource server that checks it rejects the token.</summary>
    internal static void DropDeniedApps(ClaimsPrincipal principal, AppAccessDecision access)
    {
        principal.SetScopes(access.WithoutDeniedScopes(principal.GetScopes()));
        principal.SetResources(access.WithoutDeniedAudiences(principal.GetResources()));
    }

    /// <summary><see cref="ResourceIndicatorHandler"/> refuses the whole request when one
    /// <c>resource</c> is not granted; a refused App must only cost its own part.</summary>
    private static void DropDeniedResources(OpenIddictRequest request, AppAccessDecision access)
    {
        var requested = request.GetResources();
        var kept = access.WithoutDeniedAudiences(requested).ToArray();
        if (kept.Length != requested.Length) request.Resources = [.. kept];
    }

    internal static void RecordAppAccessDenied(HttpContext httpContext, Guid userId, string? clientId, string operation) =>
        httpContext.RequestServices.GetRequiredService<ISecurityAuditLog>().RecordTelemetry(new SecurityAuditRecord
        {
            EventType = AuditEvents.AppAccessDenied,
            Severity = AuditSeverity.Warning,
            TargetSubjectId = userId,
            OAuthClientId = clientId,
            OutcomeCode = AuditOutcomes.Rejected,
            ReasonCode = "not_assigned",
            OperationCode = operation,
        });

    /// <summary>
    /// The locked authorize query a consent ticket replays. A spent
    /// <c>consent_ticket</c> / <c>deny_ticket</c> marker from an earlier round
    /// must not ride along: the consent endpoint appends a fresh one, and a
    /// doubled parameter would no longer read as a single value — the re-entry
    /// could never redeem it and the user would loop back to /consent.
    /// </summary>
    private static string WithoutTicketMarkers(IQueryCollection query)
    {
        var kept = query
            .Where(p => p.Key is not ("consent_ticket" or "deny_ticket"))
            .SelectMany(p => p.Value, (p, value) => KeyValuePair.Create(p.Key, value));
        return QueryString.Create(kept).Value ?? string.Empty;
    }

    private static async Task<bool> AllowsRememberConsentAsync(
        IOpenIddictApplicationManager applicationManager,
        object application,
        string? requestRedirectUri)
    {
        var properties = await applicationManager.GetPropertiesAsync(application);
        // A dynamic client's stored flag was never anyone's choice (DCR and CIMD
        // always wrote false); what decides is whether its identity is assured.
        if (properties.TryGetValue(
                Modgud.Domain.OAuth.Applications.OAuthApplicationPropertyKeys.DcrIsDynamicallyRegistered,
                out var dynamic)
            && dynamic.ValueKind == System.Text.Json.JsonValueKind.True)
        {
            return Modgud.Domain.OAuth.Common.DynamicClientConsent.MayRemember(
                await applicationManager.HasClientTypeAsync(application, ClientTypes.Confidential),
                requestRedirectUri);
        }

        return !properties.TryGetValue(
                   Modgud.Domain.OAuth.Applications.OAuthApplicationPropertyKeys.AllowRememberConsent,
                   out var element)
               || element.ValueKind != System.Text.Json.JsonValueKind.False;
    }

    /// <summary>
    /// Redeems the <c>?consent_ticket={id}</c> the consent endpoint appends on
    /// approval. Genuine means: approved (consumed, not denied), bound to this
    /// user and client, for exactly the scopes now requested, consumed within
    /// the last two minutes, and not redeemed before. Returns the scopes the
    /// user approved; anything else returns null and the caller re-prompts — a
    /// forged marker buys nothing.
    /// </summary>
    private static async Task<IReadOnlyList<string>?> TryRedeemConsentTicketAsync(
        HttpContext httpContext,
        OpenIddictRequest request,
        IReadOnlyCollection<string> requestedScopes,
        Guid userId,
        IDocumentSession session)
    {
        // Read the raw query, not the OpenIddict request: under PAR the request
        // is rebuilt from the pushed payload and never carries this marker.
        if (httpContext.Request.Query["consent_ticket"] is not [{ Length: > 0 } raw]
            || !Guid.TryParseExact(raw, "N", out var ticketId))
        {
            return null;
        }

        var ticket = await session.LoadAsync<ConsentTicket>(ticketId);
        var now = DateTimeOffset.UtcNow;
        if (ticket is not { ConsumedAt: not null, DeniedAt: null, RedeemedAt: null, ApprovedScopes: not null }
            || ticket.Subject != userId
            || !string.Equals(ticket.ClientId, request.ClientId, StringComparison.Ordinal)
            || ticket.ConsumedAt < now.AddMinutes(-2)
            || !ticket.RequestedScopes.ToHashSet(StringComparer.Ordinal).SetEquals(requestedScopes))
        {
            return null;
        }

        ticket.RedeemedAt = now;
        session.Store(ticket);
        try
        {
            await session.SaveChangesAsync();
        }
        catch (JasperFx.ConcurrencyException)
        {
            // Lost the race to a parallel re-entry. Drop the stale write so the
            // consent ticket the caller stores next can still be saved.
            session.EjectAllPendingChanges();
            return null;
        }

        return ticket.ApprovedScopes;
    }

    private static async Task<IResult> ExchangeAsync(
        HttpContext httpContext,
        IOpenIddictApplicationManager applicationManager,
        IOpenIddictAuthorizationManager authorizationManager,
        IOpenIddictScopeManager scopeManager,
        SignInManager<ApplicationUser> signInManager,
        UserManager<ApplicationUser> userManager,
        IPermissionService permissionService,
        IClientSessionService clientSessionService,
        CimdClientResolver cimdResolver,
        IEmailOtpService emailOtpService,
        RealmScopedFido2Factory fido2Factory,
        RpIdResolver rpIdResolver,
        ActivationProofRegistry activationProofs,
        IApplicationSettingsResolver applicationSettingsResolver,
        IDocumentSession session,
        AppSettings settings,
        IOAuthGrantRevoker grantRevoker,
        IStaffingRevoker staffingRevoker,
        Wolverine.IMessageBus bus)
    {
        var request = httpContext.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");

        // ADR-0011 — first-signal-consistency (mirror of the authorize check, and
        // the only gate for client_credentials which skips authorize entirely):
        // a request on an Application subdomain must present a client that belongs
        // to that App or is realm-wide.
        var consistencyError = await ValidateFirstSignalConsistencyAsync(
            httpContext, request.ClientId, session, cimdResolver, httpContext.RequestAborted);
        if (consistencyError is not null) return consistencyError;

        // Stufe-3 scope restriction. Code/refresh-grant scopes were already
        // validated at /connect/authorize time, but defence in depth — and
        // client_credentials skips the authorize step entirely so we MUST
        // validate here too.
        var scopeError = await ValidateScopeRestrictionAsync(
            request.ClientId, request.GetScopes(), session, cimdResolver, httpContext.RequestAborted);
        if (scopeError is not null) return scopeError;

        // OAUTH-14 — refuse to mint tokens for a disabled client / disabled
        // scope even when the request would otherwise succeed. Reject early
        // so we don't waste cycles on signature validation for a request
        // that can't possibly produce a usable token.
        if (!string.IsNullOrEmpty(request.ClientId))
        {
            var clientApp = await applicationManager.FindByClientIdAsync(request.ClientId);
            if (clientApp is not null && !await IsApplicationEnabledAsync(applicationManager, clientApp))
            {
                return ForbidInvalidGrant("The OAuth client is disabled.");
            }
        }
        var enabledScopeError = await ValidateScopesEnabledAsync(request.GetScopes(), session);
        if (enabledScopeError is not null) return enabledScopeError;

        // OAUTH-10 — RFC 6749 §10.4 / OAuth 2.1 §4.13.2 refresh-token reuse
        // detection. Once the short SetRefreshTokenReuseLeeway window (see
        // OpenIddictExtensions) has elapsed, OpenIddict's own stock
        // Protection.ValidateTokenEntry handler detects a redeemed-token
        // replay and revokes the whole token family during authentication-
        // middleware processing — before routing even reaches this delegate.
        // Auditing (security event + warning log) is recorded by
        // RefreshTokenReuseAuditHandler, which mirrors the same leeway and runs
        // immediately before that stock handler.

        if (request.IsAuthorizationCodeGrantType() || request.IsRefreshTokenGrantType() || request.IsDeviceCodeGrantType())
        {
            var result = await httpContext.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            var subject = result.Principal?.GetClaim(Claims.Subject);
            if (string.IsNullOrEmpty(subject)) return ForbidInvalidGrant("The token is no longer valid.");

            // MG-FT-04/06 — position tokens carry a POSITION subject, not a
            // person: dispatch before the user branch (the user lookup below
            // could never resolve a position id). Enrollment chain → §11.6;
            // staffing chain → the §14 refresh.
            var positionTokenUse = result.Principal?.GetClaim(PositionTokenClaimTypes.TokenUse);
            if (string.Equals(positionTokenUse, PositionTokenUses.TerminalEnrollment, StringComparison.Ordinal))
            {
                return await ExchangeTerminalEnrollmentAsync(
                    httpContext, request, result.Principal!, settings, session,
                    applicationManager, authorizationManager, grantRevoker, bus);
            }

            if (string.Equals(positionTokenUse, PositionTokenUses.StaffingSession, StringComparison.Ordinal))
            {
                return await ExchangeStaffingRefreshAsync(
                    httpContext, request, result.Principal!, settings, session,
                    scopeManager, permissionService, activationProofs, grantRevoker, staffingRevoker, bus);
            }

            var user = await userManager.FindByIdAsync(subject);
            if (user is null) return ForbidInvalidGrant("The token is no longer valid.");

            if (!await signInManager.CanSignInAsync(user) || !user.IsActive || user.IsDeleted)
            {
                return ForbidInvalidGrant("The user is no longer allowed to sign in.");
            }

            // OAUTH-07 — security-stamp parity check. The stamp is rotated on
            // password change, password reset, account deactivate/delete, and
            // explicit force-logout (see SESSION-01 in Program.cs for the cookie
            // side). Audit #11: RBAC mutations (group/role/permission changes) are
            // FK-based and do NOT rotate the stamp — a demotion is therefore picked
            // up at the NEXT refresh, which re-reads durable permissions via
            // BakeFederatedResourceAccessAsync, not instantly. Refresh-token grant
            // honors the stamp kill-switch: if the stamp embedded in the original
            // token no longer matches the user's current stamp, refuse to issue a
            // fresh access token. Without this check a stolen-or-compromised refresh
            // token stays valid for the full RefreshTokenLifetimeDays (14d default)
            // regardless of password resets and account deactivations in between.
            var tokenStamp = result.Principal?.FindFirstValue("AspNet.Identity.SecurityStamp");
            var currentStamp = await userManager.GetSecurityStampAsync(user);
            if (!string.IsNullOrEmpty(tokenStamp) &&
                !string.Equals(tokenStamp, currentStamp, StringComparison.Ordinal))
            {
                return ForbidInvalidGrant("The user's security profile has changed; please sign in again.");
            }

            // ADR 0025 — a token family never outlives a raised requirement: when the
            // target App (or the user's own second factor) now asks for more than the
            // sign-in behind this refresh token proved, the client signs in again.
            // Refresh tokens minted before sign-in factors were recorded carry none and
            // are left to run out.
            var tokenFactors = SignInAssurance.ReadFactors(result.Principal);
            if (request.IsRefreshTokenGrantType() && tokenFactors.Count > 0)
            {
                var requirements = httpContext.RequestServices.GetRequiredService<ISignInRequirementService>();
                // A refresh rarely repeats resource=; the token's own audiences name the APIs.
                var target = await requirements.ResolveTargetAsync(
                    request.ClientId,
                    request.GetResources().Concat(result.Principal?.GetResources() ?? []),
                    httpContext.RequestAborted);
                var decision = await requirements.EvaluateAsync(
                    user, target, tokenFactors, SignInSurface.Native, startSetupGrace: false, httpContext.RequestAborted);
                // Refresh cannot award an unstarted setup grace after a policy change.
                // An interactive sign-in starts it; an existing deadline is still honoured.
                if (!decision.IsSatisfied || (decision.SetupPending && decision.SetupDueAt is null))
                    return ForbidInvalidGrant("The application now requires a stronger sign-in; please sign in again.");
            }

            var originalScopes = result.Principal?.GetScopes();

            // EG-03 — the checks above saw request.GetScopes(), which a refresh / code /
            // device exchange usually leaves empty, while the new principal carries the
            // ORIGINAL granted scopes. Revalidate exactly those: a scope disabled, a client
            // unlinked from the scope's App, or a dynamic-client opt-in withdrawn after the
            // grant must not be minted again.
            if (originalScopes is { IsDefaultOrEmpty: false } grantedScopes)
            {
                var grantedScopeError =
                    await ValidateScopeRestrictionAsync(request.ClientId, grantedScopes, session, cimdResolver, httpContext.RequestAborted)
                    ?? await ValidateScopesEnabledAsync(grantedScopes, session);
                if (grantedScopeError is not null) return grantedScopeError;
            }

            // ADR 0027 — an assignment withdrawn since the grant ends here: no new token when
            // no App is left, else one without the Apps that closed.
            var appAccess = await EvaluateAppAccessAsync(
                httpContext, user.Id, result.Principal, request.ClientId,
                originalScopes ?? [], request.GetResources());
            if (appAccess.IsDenied)
            {
                RecordAppAccessDenied(httpContext, user.Id, request.ClientId, "token");
                return ForbidInvalidGrant(AppAccessDeniedDescription);
            }
            DropDeniedResources(request, appAccess);

            var principal = await CreateClaimsPrincipalAsync(
                user, request, scopeManager,
                originalScopes is { } scopesOfGrant ? appAccess.WithoutDeniedScopes(scopesOfGrant).ToList() : null,
                userManager,
                cookiePrincipal: result.Principal);
            DropDeniedApps(principal, appAccess);

            var authorizationId = result.Principal?.GetAuthorizationId();
            if (request.IsRefreshTokenGrantType())
            {
                var rawClientSessionId = result.Principal?
                    .FindFirstValue(SessionClaimTypes.ClientSessionId);
                if (!Guid.TryParse(rawClientSessionId, out var clientSessionId) ||
                    string.IsNullOrEmpty(request.ClientId) ||
                    await clientSessionService.ValidateAndTouchAsync(
                        user.Id,
                        clientSessionId,
                        request.ClientId,
                        authorizationId,
                        httpContext.RequestAborted) is null)
                {
                    return ForbidInvalidGrant("The client session has expired or was revoked; please sign in again.");
                }

                principal.SetAuthorizationId(authorizationId);
                principal.SetClaim(SessionClaimTypes.ClientSessionId, clientSessionId.ToString());
            }
            else if (principal.HasScope(Scopes.OfflineAccess))
            {
                var application = await applicationManager.FindByClientIdAsync(request.ClientId!)
                    ?? throw new InvalidOperationException("The application cannot be found.");
                var clientPk = await applicationManager.GetIdAsync(application) ?? string.Empty;
                var sessionAuthorization = await authorizationManager.CreateAsync(
                    principal: principal,
                    subject: user.Id.ToString(),
                    client: clientPk,
                    type: AuthorizationTypes.AdHoc,
                    scopes: principal.GetScopes());
                authorizationId = await authorizationManager.GetIdAsync(sessionAuthorization)
                    ?? throw new InvalidOperationException("The client-session authorization has no id.");
                principal.SetAuthorizationId(authorizationId);

                var clientSession = await clientSessionService.CreateAsync(
                    new CreateClientSessionRequest(
                        user.Id,
                        request.ClientId!,
                        clientPk,
                        authorizationId,
                        await applicationManager.GetDisplayNameAsync(application),
                        httpContext.Connection.RemoteIpAddress?.ToString(),
                        httpContext.Request.Headers.UserAgent.ToString()),
                    httpContext.RequestAborted);
                principal.SetClaim(SessionClaimTypes.ClientSessionId, clientSession.Id.ToString());
            }
            else
            {
                // No refresh token will be issued, so this is not a long-lived
                // client/device session. Keep the authorization produced by the
                // code/device flow and do not add an orphan ClientSession row.
                principal.SetAuthorizationId(authorizationId);
            }

            if (principal.HasScope(Scopes.OfflineAccess))
            {
                var clientSessionPolicy = await clientSessionService.ResolvePolicyAsync(
                    request.ClientId!, httpContext.RequestAborted);
                principal.SetRefreshTokenLifetime(clientSessionPolicy.IdleLifetime);
            }

            // Federation v1.1: bake the federated resource_access (durable ∪
            // session-derived) into the access token HERE, while the carrier is
            // still on the principal. Needed for BOTH client types — OpenIddict
            // strips the no-destination carrier from the access token (and from the
            // reference payload), so it can't be read back at UserInfo for either.
            await BakeFederatedResourceAccessAsync(
                principal, user.Id, request, session, permissionService);

            return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        }

        if (request.IsClientCredentialsGrantType())
        {
            var application = await applicationManager.FindByClientIdAsync(request.ClientId!)
                ?? throw new InvalidOperationException("The application cannot be found.");

            var clientId = await applicationManager.GetClientIdAsync(application);

            // Phase 2C — resolve the linked Service Account if any. The link
            // lives on OAuthApplicationState; the OpenIddict manager doesn't
            // surface it, so go through the projection directly.
            var appState = await session.Query<OAuthApplicationState>()
                .FirstOrDefaultAsync(x => x.ClientId == clientId && !x.IsDeleted);

            string subjectClaim;
            string? nameClaim;
            Guid? principalId = null;

            if (appState?.LinkedServiceAccountId is Guid saId)
            {
                var sa = await session.LoadAsync<ServiceAccount>(saId);
                if (sa is null || sa.IsDeleted || !sa.IsActive)
                    return ForbidInvalidGrant("The Service Account linked to this client is no longer active.");
                subjectClaim = sa.Id.ToString();
                nameClaim = sa.AccountName;
                principalId = sa.Id;
            }
            else
            {
                // Legacy fallback: an unlinked client_credentials client (only
                // seeded data or pre-Phase-2C clients before the Step 8
                // migration ran). Behaves like the legacy IdP — sub = client_id —
                // so existing M2M consumers keep working until they get
                // migrated to a Service Account.
                subjectClaim = clientId!;
                nameClaim = await applicationManager.GetDisplayNameAsync(application);
            }

            var identity = new ClaimsIdentity(
                authenticationType: TokenValidationParameters.DefaultAuthenticationType,
                nameType: Claims.Name,
                roleType: Claims.Role);

            identity.SetClaim(Claims.Subject, subjectClaim);
            identity.SetClaim(Claims.Name, nameClaim);
            identity.SetScopes(request.GetScopes());

            var clientResources = await scopeManager.ListResourcesAsync(identity.GetScopes()).ToListAsync();
            if (!string.IsNullOrEmpty(clientId) && !clientResources.Contains(clientId))
            {
                clientResources.Add(clientId);
            }
            identity.SetResources(clientResources);

            // Phase 2C — per-audience resource_access emission on the access
            // token itself. The cc-flow has no UserInfo round-trip in practice
            // (no openid scope), so embedding the block in the JWT is the
            // only way the resource server sees the SA's permissions / roles
            // for the requested audiences. Mirrors the UserInfo behaviour
            // for human tokens.
            if (principalId is Guid pid)
            {
                var wantsRoles = identity.GetScopes().Contains(Scopes.Roles);
                var wantsPermissions = identity.GetScopes().Contains("permissions");
                // B6-02: ResourceIndicatorHandler later narrows aud to the requested
                // resource= set but does not rebuild this claim, so build it for that set
                // here (as the user path does), not for every audience the scopes grant.
                var requestedResources = request.GetResources();
                var accessAudiences = requestedResources.IsDefaultOrEmpty
                    ? clientResources
                    : clientResources.Where(r => requestedResources.Contains(r, StringComparer.Ordinal)).ToList();
                var resourceAccess = await BuildResourceAccessAsync(
                    pid, accessAudiences, wantsRoles, wantsPermissions, session, permissionService);
                if (resourceAccess is not null)
                {
                    identity.SetClaim("resource_access",
                        System.Text.Json.JsonSerializer.SerializeToElement(resourceAccess));
                }
            }

            identity.SetDestinations(static claim => claim.Type switch
            {
                Claims.Name or Claims.Subject => new[] { Destinations.AccessToken, Destinations.IdentityToken },
                // Hub-boundary defense-in-depth (decision D): the cc-flow never
                // copies the session-group carrier (fresh identity, no cookie), but
                // pin it to NO destination here too so any future drift that adds
                // it can't fall through to the access-token default and leak.
                FederationClaimTypes.SessionGroup => Array.Empty<string>(),
                _ => new[] { Destinations.AccessToken },
            });

            return Results.SignIn(new ClaimsPrincipal(identity), properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        }

        // ADR-0010 — native (cookieless) passwordless token grants. A clean
        // per-grant_type branch (Phasing rule 1) so the passkey grant (phase 2)
        // is an additive entry, not surgery. Each grant verifies its factor
        // server-side and mints tokens via the same principal -> SignIn pipeline
        // the code/refresh grant uses; no cookie, no browser.
        if (string.Equals(request.GrantType, CocoarGrantTypes.Otp, StringComparison.Ordinal))
        {
            return await ExchangeNativeOtpAsync(
                request, httpContext, applicationSettingsResolver, session, userManager, signInManager, scopeManager,
                applicationManager, authorizationManager, permissionService,
                clientSessionService, emailOtpService, httpContext.RequestAborted);
        }

        if (string.Equals(request.GrantType, CocoarGrantTypes.Magic, StringComparison.Ordinal))
        {
            return await ExchangeNativeMagicAsync(
                request, httpContext, applicationSettingsResolver, session, userManager, signInManager, scopeManager,
                applicationManager, authorizationManager, permissionService,
                clientSessionService, httpContext.RequestAborted);
        }

        if (string.Equals(request.GrantType, CocoarGrantTypes.Passkey, StringComparison.Ordinal))
        {
            return await ExchangeNativePasskeyAsync(
                request, httpContext, applicationSettingsResolver, session, userManager, signInManager, scopeManager,
                applicationManager, authorizationManager, permissionService,
                clientSessionService, fido2Factory, rpIdResolver, httpContext.RequestAborted);
        }

        // MG-FT-05 — a passkey tap on an enrolled terminal opens a
        // StaffingSession for the POSITION (plan §13).
        if (string.Equals(request.GrantType, PositionGrantTypes.StaffingSession, StringComparison.Ordinal))
        {
            if (string.Equals((string?)request.GetParameter("step_up"), "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals((string?)request.GetParameter("step_up"), "1", StringComparison.Ordinal))
            {
                return await ExchangeStaffingStepUpAsync(
                    request, httpContext, settings, session, scopeManager,
                    permissionService, activationProofs, httpContext.RequestAborted);
            }
            return await ExchangeStaffingAsync(
                request, httpContext, settings, session,
                scopeManager, applicationManager, authorizationManager, permissionService,
                activationProofs, grantRevoker, bus, httpContext.RequestAborted);
        }

        throw new InvalidOperationException("The specified grant type is not supported.");

        static IResult ForbidInvalidGrant(string description) =>
            Results.Forbid(
                new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidGrant,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
                }),
                new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
    }

    // ──────────────────── MG-FT-04 terminal enrollment (§11.6) ────────────────

    /// <summary>
    /// Token-endpoint dispatch for tokens with
    /// <c>token_use = terminal_enrollment</c> — the POSITION-subject chain a
    /// terminal lives on between enrollment and its first staffing ceremony.
    /// Two grants only:
    /// <list type="bullet">
    ///   <item><description><c>device_code</c> — the one-time enrollment
    ///   exchange: pins the device's DPoP key onto the slot (Enrolled event,
    ///   Pending → Active) and anchors the chain on a fresh ad-hoc
    ///   authorization.</description></item>
    ///   <item><description><c>refresh_token</c> — keeps the enrollment chain
    ///   alive across shifts; the plan only spells out the staffing refresh
    ///   (MG-FT-06), but without this branch the generic refresh path would
    ///   try to load a USER by the position subject and kill the chain.
    ///   </description></item>
    /// </list>
    /// DPoP proof-of-possession is enforced upstream (device-code ledger
    /// handler + RequireDpop on the client) — here we only re-check the
    /// business state and, at enrollment, require a key to pin.
    /// </summary>
    private static async Task<IResult> ExchangeTerminalEnrollmentAsync(
        HttpContext httpContext,
        OpenIddictRequest request,
        ClaimsPrincipal tokenPrincipal,
        AppSettings settings,
        IDocumentSession session,
        IOpenIddictApplicationManager applicationManager,
        IOpenIddictAuthorizationManager authorizationManager,
        IOAuthGrantRevoker grantRevoker,
        Wolverine.IMessageBus bus)
    {
        static IResult Refuse(string description) =>
            ForbidNativeGrant(Errors.InvalidGrant, description);

        if (!settings.Features.PositionTerminals)
            return Refuse("Position terminals are not enabled.");

        if (!request.IsDeviceCodeGrantType() && !request.IsRefreshTokenGrantType())
            return Refuse("The token is no longer valid.");

        var isControlV2 = string.Equals(
            tokenPrincipal.GetClaim(PositionTokenClaimTypes.PrincipalType),
            PositionPrincipalTypes.Terminal,
            StringComparison.Ordinal);
        if (!Guid.TryParse(tokenPrincipal.GetClaim(Claims.Subject), out var subjectId) ||
            !Guid.TryParse(tokenPrincipal.GetClaim(PositionTokenClaimTypes.TerminalId), out var terminalClaimId))
        {
            return Refuse("The token is no longer valid.");
        }
        var terminalId = isControlV2 ? subjectId : terminalClaimId;
        var legacyPositionId = isControlV2 ? (Guid?)null : subjectId;

        var ct = httpContext.RequestAborted;
        var terminal = await session.LoadAsync<TerminalEnrollment>(terminalId, ct);
        if (terminal is null)
            return Refuse("The terminal no longer exists.");
        var allowedPositionIds = terminal.EffectiveAllowedPositionIds;
        if (legacyPositionId is { } legacy &&
            (allowedPositionIds.Count != 1 || allowedPositionIds[0] != legacy))
            return Refuse("This legacy control-token chain requires re-enrollment before the terminal assignment can change.");

        PositionPrincipal? legacyPosition = null;
        if (legacyPositionId is { } legacyId)
        {
            legacyPosition = await session.LoadAsync<PositionPrincipal>(legacyId, ct);
            if (legacyPosition is null || legacyPosition.IsDeleted || !legacyPosition.TerminalPolicy.Enabled)
                return Refuse("The position no longer exists or terminal use is disabled.");
        }
        else
        {
            var hasUsablePosition = false;
            foreach (var allowedId in allowedPositionIds)
            {
                var allowed = await session.LoadAsync<PositionPrincipal>(allowedId, ct);
                if (allowed is { IsDeleted: false, IsActive: true } && allowed.TerminalPolicy.Enabled)
                {
                    hasUsablePosition = true;
                    break;
                }
            }
            if (!hasUsablePosition)
                return Refuse("The terminal has no usable position assignment.");
        }

        if (request.IsRefreshTokenGrantType())
        {
            if (!string.Equals(request.ClientId, terminal.ClientId, StringComparison.Ordinal))
                return Refuse("The client does not own this terminal slot.");
            if (terminal.Status != TerminalEnrollmentStatus.Active)
                return Refuse("The terminal slot is no longer active.");

            var refreshed = isControlV2
                ? TerminalEnrollmentPrincipal.CreateV2(terminal)
                : TerminalEnrollmentPrincipal.Create(legacyPosition!, terminal);
            refreshed.SetAuthorizationId(tokenPrincipal.GetAuthorizationId());
            return Results.SignIn(refreshed, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        }

        // device_code — the one-time enrollment exchange. FetchForWriting
        // guards the Pending→Active transition with the stream version, so two
        // racing polls can never both enroll (the loser's SaveChanges throws).
        var stream = await session.Events.FetchForWriting<TerminalEnrollment>(terminalId, ct);
        var slot = stream.Aggregate;
        if (slot is null)
            return Refuse("The token is no longer valid.");
        if (!string.Equals(request.ClientId, slot.ClientId, StringComparison.Ordinal))
            return Refuse("The client does not own this terminal slot.");
        if (slot.Status != TerminalEnrollmentStatus.Pending || slot.EnrollmentAuthorizationId is not null)
            return Refuse("The terminal slot is not pending enrollment; re-enrollment requires a fresh slot.");
        // B3-P3 — the approval covers the position set the admin saw. A set widened
        // between approval and this first exchange needs a fresh approval.
        if (isControlV2 && TerminalEnrollmentPrincipal.PositionsBeyondApproval(tokenPrincipal, slot).Count > 0)
            return Refuse("The terminal's positions changed after the approval; approve the enrollment again.");

        string? jkt = null;
        if (string.Equals(slot.Binding, DeviceBindingIds.Dpop, StringComparison.Ordinal))
        {
        // The key to pin — validated HERE, directly from the header. It cannot
        // come from the HttpContext.Items stash and the ledger enforcement
        // cannot be trusted to have run yet: DpopProofValidationHandler and
        // DpopDeviceCodeBindingHandler both live in the ProcessSignIn pipeline,
        // which runs AFTER this method has returned — i.e. after the Enrolled
        // event below would already be committed. Without the signature check +
        // ledger comparison here, a wrong-key poll would pin the ATTACKER's key
        // onto the slot and only then fail the token response. (The pipeline
        // re-validates the same proof afterwards; the jti is only recorded
        // there, so this pre-read does not trip the replay ledger.)
        var proofHeader = httpContext.Request.Headers[DpopConstants.HeaderName];
        if (proofHeader.Count != 1)
            return Refuse("A DPoP proof is required to enroll a terminal.");
        var htu = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}{httpContext.Request.Path}";
        var proof = DpopProofValidator.Validate(
            proofHeader.ToString(), httpContext.Request.Method, htu, DateTimeOffset.UtcNow);
        if (!proof.IsValid || string.IsNullOrEmpty(proof.Jkt))
            return Refuse("A valid DPoP proof is required to enroll a terminal.");
        jkt = proof.Jkt;

        var deviceCode = request.DeviceCode;
        var binding = string.IsNullOrEmpty(deviceCode)
            ? null
            : await session.LoadAsync<DeviceCodeDpopBinding>(
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes(deviceCode))), ct);
        if (binding is null || binding.ExpiresAt <= DateTimeOffset.UtcNow)
            return Refuse("The device code is not DPoP-bound; terminal enrollment requires a device key.");
        if (!string.Equals(jkt, binding.Jkt, StringComparison.Ordinal))
            return Refuse("The DPoP proof key does not match the key this device code is bound to.");
        // G-B4-03 — everything the pipeline would still refuse (replay, nonce, client policy) is
        // decided now, before the Enrolled event below is committed.
        if (await DpopGateRefusalAsync(httpContext, request, htu, ct) is { } enrollDpopRefusal)
            return enrollDpopRefusal;
        }

        var principal = isControlV2
            ? TerminalEnrollmentPrincipal.CreateV2(slot)
            : TerminalEnrollmentPrincipal.Create(legacyPosition!, slot);

        // Durable anchor of every token this terminal will ever hold in the
        // enrollment chain — revoking it (slot revoke, §13.4) cuts the device
        // off. Created in the OpenIddict store FIRST; there is no shared
        // transaction with Marten, so a failed event append below compensates
        // by revoking the fresh authorization (§13.4).
        var application = await applicationManager.FindByClientIdAsync(request.ClientId!, ct)
            ?? throw new InvalidOperationException("The application cannot be found.");
        var clientPk = await applicationManager.GetIdAsync(application, ct)
            ?? throw new InvalidOperationException("The application has no id.");
        var authorization = await authorizationManager.CreateAsync(
            principal: principal,
            subject: (isControlV2 ? slot.Id : legacyPosition!.Id).ToString(),
            client: clientPk,
            type: AuthorizationTypes.AdHoc,
            scopes: principal.GetScopes(),
            cancellationToken: ct);
        var authorizationId = await authorizationManager.GetIdAsync(authorization, ct)
            ?? throw new InvalidOperationException("The enrollment authorization has no id.");

        try
        {
            stream.AppendOne(new TerminalEnrollmentEnrolled(
                slot.Id, jkt, authorizationId, DateTimeOffset.UtcNow));
            await session.SaveChangesAsync(ct);
        }
        catch
        {
            await grantRevoker.RevokeAuthorizationByIdAsync(authorizationId, CancellationToken.None);
            throw;
        }

        // MG-FT-09 (§17) — the slot went Pending → Active.
        foreach (var allowedPositionId in slot.EffectiveAllowedPositionIds)
        {
            await bus.PublishAsync(new PositionTerminalStatusChanged(
                allowedPositionId, slot.Id, TerminalEnrollmentStatus.Active, DateTimeOffset.UtcNow));
        }

        principal.SetAuthorizationId(authorizationId);
        return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    // ──────────────────── MG-FT-05 staffing grant (§13) ───────────────────────

    private static async Task<IResult> ExchangeStaffingStepUpAsync(
        OpenIddictRequest request,
        HttpContext httpContext,
        AppSettings settings,
        IDocumentSession session,
        IOpenIddictScopeManager scopeManager,
        IPermissionService permissionService,
        ActivationProofRegistry activationProofs,
        CancellationToken ct)
    {
        static IResult Refuse(string description) => ForbidNativeGrant(Errors.InvalidGrant, description);
        if (!settings.Features.PositionTerminals || string.IsNullOrEmpty(request.ClientId))
            return Refuse("Position terminals are not enabled.");

        var state = await session.Query<OAuthApplicationState>()
            .FirstOrDefaultAsync(x => x.ClientId == request.ClientId && !x.IsDeleted, ct);
        if (state?.ManagedTerminalEnrollmentId is not { } terminalId)
            return Refuse("The client is not a position-terminal client.");
        var terminal = await session.LoadAsync<TerminalEnrollment>(terminalId, ct);
        if (terminal is null || terminal.Status != TerminalEnrollmentStatus.Active ||
            terminal.OAuthApplicationId != state.Id ||
            !string.Equals(terminal.ClientId, request.ClientId, StringComparison.Ordinal))
            return Refuse("The terminal is not active.");

        if (string.Equals(terminal.Binding, DeviceBindingIds.Dpop, StringComparison.Ordinal))
        {
            var header = httpContext.Request.Headers[DpopConstants.HeaderName];
            if (header.Count != 1) return Refuse("A DPoP proof is required.");
            var htu = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}{httpContext.Request.Path}";
            var proof = DpopProofValidator.Validate(
                header.ToString(), httpContext.Request.Method, htu, DateTimeOffset.UtcNow);
            if (!proof.IsValid || !string.Equals(proof.Jkt, terminal.DpopJkt, StringComparison.Ordinal))
                return Refuse("The DPoP proof key does not match this terminal.");
            // G-B4-03 — decided before the ceremony is consumed below.
            if (await DpopGateRefusalAsync(httpContext, request, htu, ct) is { } stepUpDpopRefusal)
                return stepUpDpopRefusal;
        }

        if (!Guid.TryParse((string?)request.GetParameter("ceremony_id"), out var ceremonyId))
            return Refuse("Invalid or expired step-up ceremony.");
        var ceremony = await session.LoadAsync<StaffingCeremony>(ceremonyId, ct);
        if (ceremony is null || ceremony.IsExpired || ceremony.IsConsumed ||
            ceremony.StepUpForStaffingSessionId is not { } staffingSessionId ||
            ceremony.TerminalEnrollmentId != terminal.Id ||
            !string.Equals(ceremony.ClientId, request.ClientId, StringComparison.Ordinal) ||
            (string.Equals(terminal.Binding, DeviceBindingIds.Dpop, StringComparison.Ordinal) &&
             !string.Equals(ceremony.DpopJkt, terminal.DpopJkt, StringComparison.Ordinal)))
            return Refuse("Invalid or expired step-up ceremony.");

        var staffing = await session.LoadAsync<StaffingSession>(staffingSessionId, ct);
        var now = DateTimeOffset.UtcNow;
        if (staffing is not { Status: StaffingSessionStatus.Active } ||
            staffing.AbsoluteExpiresAt <= now ||
            staffing.TerminalEnrollmentId != terminal.Id ||
            staffing.PositionPrincipalId != ceremony.PositionPrincipalId ||
            terminal.ActiveStaffingSessionId != staffing.Id ||
            !terminal.EffectiveAllowedPositionIds.Contains(staffing.PositionPrincipalId))
            return Refuse("The staffing session is no longer active.");

        var position = await session.LoadAsync<PositionPrincipal>(staffing.PositionPrincipalId, ct);
        if (position is null || position.IsDeleted || !position.IsActive || !position.TerminalPolicy.Enabled)
            return Refuse("The position is no longer available.");
        var methodId = string.IsNullOrWhiteSpace(ceremony.MethodId)
            ? ActivationProofMethodIds.PersonalPasskey
            : ceremony.MethodId;
        var realm = await session.LoadAsync<RealmSettingsDoc>(RealmSettingsDoc.SingletonId, ct);
        var requiredProof = realm?.PositionSecurity?.RequiredProofCapabilities ?? ProofCapability.None;
        var requiredBinding = realm?.PositionSecurity?.RequiredBindingCapabilities ?? BindingCapability.None;
        if (!position.TerminalPolicy.AllowedActivationProofs.Contains(methodId, StringComparer.Ordinal) ||
            !position.TerminalPolicy.AllowedDeviceBindings.Contains(terminal.Binding, StringComparer.Ordinal) ||
            !PositionTerminalSecurity.ProofMeetsFloor(methodId, requiredProof) ||
            !PositionTerminalSecurity.BindingMeetsFloor(terminal.Binding, requiredBinding) ||
            !activationProofs.TryGet(methodId, out var activationProof))
            return Refuse("The step-up proof or terminal binding is no longer allowed.");

        ceremony.ConsumedAt = now;
        session.Store(ceremony);
        try { await session.SaveChangesAsync(ct); }
        catch (JasperFx.ConcurrencyException) { return Refuse("Invalid or expired step-up ceremony."); }

        var assertion = (string?)request.GetParameter("assertion");
        if (string.IsNullOrWhiteSpace(assertion)) return Refuse("Step-up proof verification failed.");
        var result = await activationProof.CompleteAsync(
            new ActivationContext(position, terminal, ceremony), assertion, ct);
        if (result.Failure is not null || result.Evidence is not { } evidence)
            return Refuse(result.Failure?.Message ?? "Step-up proof verification failed.");

        var principal = StaffingPrincipal.Create(position, terminal, staffing.Id, now, evidence.MethodId);
        principal.SetClaim(PositionTokenClaimTypes.TokenUse, PositionTokenUses.StaffingStepUp);
        principal.SetClaim(Claims.AuthenticationContextReference, PositionAuthenticationContextReferences.StaffingStepUp);
        if (ceremony.StepUpAction is not null)
            principal.SetClaim(PositionTokenClaimTypes.StepUpAction, ceremony.StepUpAction);
        if (ceremony.StepUpNonce is not null)
            principal.SetClaim(PositionTokenClaimTypes.StepUpNonce, ceremony.StepUpNonce);

        // A step-up proves freshness for the current session; it must never
        // widen that session by accepting a new scope set from this request.
        principal.SetScopes(ceremony.StepUpScopes);
        var resources = await scopeManager.ListResourcesAsync(principal.GetScopes(), ct).ToListAsync(ct);
        principal.SetResources(resources);
        var resourceAccess = await BuildResourceAccessAsync(
            position.Id, resources, wantsRoles: true, wantsPermissions: true, session, permissionService);
        if (resourceAccess is not null)
            principal.SetClaim("resource_access", JsonSerializer.SerializeToElement(resourceAccess));

        // Claims are complete now: mark the whole principal for the access
        // token, including the step-up action/nonce and resource_access.
        principal.SetDestinations(_ => [Destinations.AccessToken]);

        var lifetime = staffing.AbsoluteExpiresAt - now;
        if (lifetime > TimeSpan.FromSeconds(60)) lifetime = TimeSpan.FromSeconds(60);
        if (lifetime <= TimeSpan.Zero) return Refuse("The staffing session is no longer active.");
        principal.SetAccessTokenLifetime(lifetime);
        principal.SetAuthorizationId(staffing.OAuthAuthorizationId);
        return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// Redeems a passkey tap on an enrolled terminal into a
    /// <see cref="StaffingSession"/> (plan §13.3, steps in order). Everything
    /// the token authorizes is derived from the terminal client and the
    /// ceremony pinned at begin — the request chooses only scopes (validated
    /// upstream) and supplies the assertion. Concurrency (§13.5): the terminal
    /// stream's version guards the activation — of two racing taps exactly one
    /// commit wins; the loser gets a retryable invalid_grant. A superseded
    /// active session ends as ReplacedByNewActivation in the SAME commit and
    /// its authorization is revoked right after.
    /// </summary>
    private static async Task<IResult> ExchangeStaffingAsync(
        OpenIddictRequest request,
        HttpContext httpContext,
        AppSettings settings,
        IDocumentSession session,
        IOpenIddictScopeManager scopeManager,
        IOpenIddictApplicationManager applicationManager,
        IOpenIddictAuthorizationManager authorizationManager,
        IPermissionService permissionService,
        ActivationProofRegistry activationProofs,
        IOAuthGrantRevoker grantRevoker,
        Wolverine.IMessageBus bus,
        CancellationToken ct)
    {
        static IResult Refuse(string description) =>
            ForbidNativeGrant(Errors.InvalidGrant, description);

        if (!settings.Features.PositionTerminals)
            return ForbidNativeGrant(Errors.UnsupportedGrantType, "This grant type is not enabled.");

        // §13.3 steps 1–3 — the redeeming client must be a terminal-managed
        // client with an intact position/terminal link. (The fixed profile is
        // creation-enforced and admin-locked; DPoP is demanded unconditionally
        // below, which is stronger than re-reading the RequireDpop flag.)
        if (string.IsNullOrEmpty(request.ClientId))
            return ForbidNativeGrant(Errors.InvalidClient, "client_id is required.");

        var state = await session.Query<OAuthApplicationState>()
            .FirstOrDefaultAsync(x => x.ClientId == request.ClientId && !x.IsDeleted, ct);
        if (state?.ManagedTerminalEnrollmentId is not { } terminalId)
        {
            return Refuse("The client is not a position-terminal client.");
        }

        var terminal = await session.LoadAsync<TerminalEnrollment>(terminalId, ct);
        if (terminal is null || terminal.OAuthApplicationId != state.Id ||
            !string.Equals(terminal.ClientId, request.ClientId, StringComparison.Ordinal))
        {
            return Refuse("The client is not linked to a valid terminal slot.");
        }

        if (terminal.Status != TerminalEnrollmentStatus.Active)
            return Refuse("The terminal is not active.");

        if (string.Equals(terminal.Binding, DeviceBindingIds.Dpop, StringComparison.Ordinal))
        {
        // Proof-of-possession for THIS request, validated in-endpoint (same
        // rationale as the enrollment exchange: the DPoP pipeline handlers run
        // only after SignIn). The proof key must be the slot's enrolled key.
        var proofHeader = httpContext.Request.Headers[DpopConstants.HeaderName];
        if (proofHeader.Count != 1)
            return Refuse("A DPoP proof is required.");
        var htu = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}{httpContext.Request.Path}";
        var proof = DpopProofValidator.Validate(
            proofHeader.ToString(), httpContext.Request.Method, htu, DateTimeOffset.UtcNow);
        if (!proof.IsValid || !string.Equals(proof.Jkt, terminal.DpopJkt, StringComparison.Ordinal))
            return Refuse("The DPoP proof key is not this terminal's enrolled key.");
        // G-B4-03 — decided before the new session, the pointer move and the end of the previous
        // session are committed below (that end, and its revoke, cannot be undone).
        if (await DpopGateRefusalAsync(httpContext, request, htu, ct) is { } staffingDpopRefusal)
            return staffingDpopRefusal;
        }

        // §13.3 steps 4–5 — load + pin-check the ceremony.
        var assertionJson = (string?)request.GetParameter("assertion");
        if (!Guid.TryParse((string?)request.GetParameter("ceremony_id"), out var ceremonyId))
            return Refuse("Invalid or expired staffing ceremony.");

        var ceremony = await session.LoadAsync<StaffingCeremony>(ceremonyId, ct);
        if (ceremony is null || ceremony.IsExpired || ceremony.IsConsumed)
        {
            if (ceremony is { IsExpired: true })
            {
                session.Delete(ceremony);
                await session.SaveChangesAsync(ct);
            }
            return Refuse("Invalid or expired staffing ceremony.");
        }

        if (!string.Equals(ceremony.ClientId, request.ClientId, StringComparison.Ordinal) ||
            ceremony.TerminalEnrollmentId != terminal.Id ||
            (string.Equals(terminal.Binding, DeviceBindingIds.Dpop, StringComparison.Ordinal) &&
             !string.Equals(ceremony.DpopJkt, terminal.DpopJkt, StringComparison.Ordinal)))
        {
            return Refuse("Invalid or expired staffing ceremony.");
        }

        var evidenceMethodId = string.IsNullOrWhiteSpace(ceremony.MethodId)
            ? ActivationProofMethodIds.PersonalPasskey
            : ceremony.MethodId;
        var realm = await session.LoadAsync<RealmSettingsDoc>(RealmSettingsDoc.SingletonId, ct);
        var requiredProof = realm?.PositionSecurity?.RequiredProofCapabilities ?? ProofCapability.None;
        var requiredBinding = realm?.PositionSecurity?.RequiredBindingCapabilities ?? BindingCapability.None;
        if (!PositionTerminalSecurity.ProofMeetsFloor(evidenceMethodId, requiredProof) ||
            !PositionTerminalSecurity.BindingMeetsFloor(terminal.Binding, requiredBinding) ||
            !activationProofs.TryGet(evidenceMethodId, out var activationProof))
            return Refuse("The activation proof or terminal binding is no longer allowed.");

        bool PositionIsCurrentlyEligible(PositionPrincipal candidate) =>
            terminal.EffectiveAllowedPositionIds.Contains(candidate.Id) &&
            !candidate.IsDeleted && candidate.IsActive && candidate.TerminalPolicy.Enabled &&
            candidate.TerminalPolicy.AllowedActivationProofs.Contains(evidenceMethodId, StringComparer.Ordinal) &&
            candidate.TerminalPolicy.AllowedDeviceBindings.Contains(terminal.Binding, StringComparer.Ordinal);

        async Task<bool> ConsumeCeremonyAsync()
        {
            // Consume BEFORE proof verification/selection. The optimistic
            // update makes both proof tickets and selection continuations
            // single-use under concurrent redemption.
            ceremony.ConsumedAt = DateTimeOffset.UtcNow;
            session.Store(ceremony);
            try { await session.SaveChangesAsync(ct); return true; }
            catch (JasperFx.ConcurrencyException) { return false; }
        }

        Guid positionId;
        PositionPrincipal position;
        ActivationEvidence evidence;
        if (ceremony.VerifiedCandidates.Length > 0)
        {
            var requestedPosition = (string?)request.GetParameter("position_id");
            StaffingCandidateEvidence selected;
            if (ceremony.VerifiedCandidates.Length == 1 && string.IsNullOrWhiteSpace(requestedPosition))
                selected = ceremony.VerifiedCandidates[0];
            else
            {
                if (string.IsNullOrWhiteSpace(requestedPosition) ||
                    !ShortGuid.TryParse(requestedPosition, out Guid selectedId))
                    return Refuse("The selected position was not established by the activation proof.");
                var found = ceremony.VerifiedCandidates.FirstOrDefault(candidate =>
                    candidate.PositionPrincipalId == selectedId);
                if (found is null)
                    return Refuse("The selected position was not established by the activation proof.");
                selected = found;
            }

            positionId = selected.PositionPrincipalId;
            var selectedPosition = await session.LoadAsync<PositionPrincipal>(positionId, ct);
            if (selectedPosition is null || !PositionIsCurrentlyEligible(selectedPosition) ||
                !await activationProof.RevalidateAsync(selected.Evidence, selectedPosition, ct))
                return Refuse("The selected position is no longer available for this activation proof.");
            position = selectedPosition;
            if (!await ConsumeCeremonyAsync())
                return Refuse("Invalid or expired staffing ceremony.");
            evidence = selected.Evidence;
        }
        else if (ceremony.CandidatePositionIds.Length > 0)
        {
            var positions = new List<PositionPrincipal>();
            foreach (var candidateId in ceremony.CandidatePositionIds.Distinct())
            {
                if (!terminal.EffectiveAllowedPositionIds.Contains(candidateId)) continue;
                if (await session.LoadAsync<PositionPrincipal>(candidateId, ct) is { } candidate &&
                    PositionIsCurrentlyEligible(candidate))
                    positions.Add(candidate);
            }
            if (positions.Count == 0)
                return Refuse("No position is currently available for this activation proof.");
            if (!await ConsumeCeremonyAsync())
                return Refuse("Invalid or expired staffing ceremony.");
            if (string.IsNullOrWhiteSpace(assertionJson))
                return Refuse("Invalid or expired staffing ceremony.");

            var activation = await activationProof.CompleteCandidatesAsync(
                ceremony, assertionJson, positions, terminal, ct);
            if (activation.Failure is not null || activation.Candidates.Count == 0)
                return Refuse(activation.Failure?.Message ?? "Activation proof verification failed.");
            var eligibleIds = positions.Select(candidate => candidate.Id).ToHashSet();
            var verified = activation.Candidates
                .Where(candidate => eligibleIds.Contains(candidate.PositionPrincipalId))
                .GroupBy(candidate => candidate.PositionPrincipalId)
                .Select(group => group.First())
                .ToArray();
            if (verified.Length == 0)
                return Refuse("The activation proof does not authorize a position on this terminal.");
            if (verified.Length > 1)
            {
                var continuationNow = DateTimeOffset.UtcNow;
                var continuation = new StaffingCeremony
                {
                    Id = Guid.NewGuid(),
                    PositionPrincipalId = Guid.Empty,
                    CandidatePositionIds = verified.Select(candidate => candidate.PositionPrincipalId).ToArray(),
                    VerifiedCandidates = verified,
                    TerminalEnrollmentId = terminal.Id,
                    ClientId = terminal.ClientId,
                    DpopJkt = terminal.DpopJkt ?? string.Empty,
                    MethodId = evidenceMethodId,
                    CreatedAt = continuationNow,
                    ExpiresAt = continuationNow.AddMinutes(5),
                };
                session.Store(continuation);
                await session.SaveChangesAsync(ct);
                var names = positions.ToDictionary(candidate => candidate.Id, candidate => candidate.DisplayName);
                return Results.Ok(new
                {
                    selectionRequired = true,
                    ceremonyId = continuation.Id,
                    candidates = verified.Select(candidate => new
                    {
                        id = new ShortGuid(candidate.PositionPrincipalId).ToString(),
                        displayName = names[candidate.PositionPrincipalId],
                    }),
                });
            }

            positionId = verified[0].PositionPrincipalId;
            position = positions.Single(candidate => candidate.Id == positionId);
            evidence = verified[0].Evidence;
        }
        else
        {
            positionId = ceremony.PositionPrincipalId;
            if (!terminal.EffectiveAllowedPositionIds.Contains(positionId) ||
                (state.LinkedPositionPrincipalId is { } legacyPositionId &&
                 (terminal.EffectiveAllowedPositionIds.Count != 1 || legacyPositionId != positionId)))
                return Refuse("The selected position is not allowed on this terminal.");
            var selectedPosition = await session.LoadAsync<PositionPrincipal>(positionId, ct);
            if (selectedPosition is null || !PositionIsCurrentlyEligible(selectedPosition))
                return Refuse("Terminal use is disabled for this position.");
            position = selectedPosition;
            if (!await ConsumeCeremonyAsync())
                return Refuse("Invalid or expired staffing ceremony.");
            if (string.IsNullOrWhiteSpace(assertionJson))
                return Refuse("Invalid or expired staffing ceremony.");

            var activation = await activationProof.CompleteAsync(
                new ActivationContext(position, terminal, ceremony), assertionJson, ct);
            if (activation.Failure is not null || activation.Evidence is not { } completedEvidence)
                return Refuse(activation.Failure?.Message ?? "Activation proof verification failed.");
            evidence = completedEvidence;
        }

        // §13.3 step 16 — scopes: offline_access keeps the shift refreshable;
        // requested scopes passed the client/app restriction gates at the top
        // of ExchangeAsync. Audiences resolve from the granted scopes; the
        // position's own roles + permissions are embedded per audience (§7.3).
        var now = DateTimeOffset.UtcNow;
        var sessionId = Guid.NewGuid();
        var principal = StaffingPrincipal.Create(position, terminal, sessionId, now, evidence.MethodId);

        var scopes = request.GetScopes();
        if (!scopes.Contains(Scopes.OfflineAccess)) scopes = scopes.Add(Scopes.OfflineAccess);
        principal.SetScopes(scopes);
        var resources = await scopeManager.ListResourcesAsync(principal.GetScopes(), ct).ToListAsync(ct);
        principal.SetResources(resources);
        // G-B4-03 — ResourceIndicatorHandler would refuse an unauthorised `resource` only after the
        // commit below; the same rule, decided first.
        var unauthorisedResource = request.GetResources().FirstOrDefault(r => !resources.Contains(r, StringComparer.Ordinal));
        if (unauthorisedResource is not null)
            return ForbidNativeGrant(Errors.InvalidTarget,
                $"The resource '{unauthorisedResource}' is not authorised for the requested scopes or client.");

        var resourceAccess = await BuildResourceAccessAsync(
            positionId, resources, wantsRoles: true, wantsPermissions: true, session, permissionService);
        if (resourceAccess is not null)
        {
            principal.SetClaim("resource_access", JsonSerializer.SerializeToElement(resourceAccess));
        }
        principal.SetDestinations(_ => [Destinations.AccessToken]);

        // §7.4 — short access tokens; the refresh chain lives exactly as long
        // as the session's absolute end, which no refresh ever moves.
        var sessionLifetime = position.TerminalPolicy.StaffingSessionLifetime;
        if (sessionLifetime > position.TerminalPolicy.MaximumStaffingSessionLifetime)
            sessionLifetime = position.TerminalPolicy.MaximumStaffingSessionLifetime;
        var absoluteExpiresAt = now + sessionLifetime;
        principal.SetAccessTokenLifetime(sessionLifetime < TimeSpan.FromMinutes(10) ? sessionLifetime : TimeSpan.FromMinutes(10));
        principal.SetRefreshTokenLifetime(sessionLifetime);

        // §13.3 steps 17–20 + §13.5 — the activation lock: the terminal
        // stream's version guards the pointer; of two racing taps exactly one
        // SaveChanges wins. A still-active previous session ends in the SAME
        // commit (ReplacedByNewActivation).
        var terminalStream = await session.Events.FetchForWriting<TerminalEnrollment>(terminal.Id, ct);
        var slot = terminalStream.Aggregate;
        if (slot is null || slot.Status != TerminalEnrollmentStatus.Active)
            return Refuse("The terminal is not active.");

        StaffingSession? superseded = null;
        if (slot.ActiveStaffingSessionId is { } oldSessionId)
        {
            superseded = await session.LoadAsync<StaffingSession>(oldSessionId, ct);
            if (superseded is { Status: StaffingSessionStatus.Active })
            {
                session.Events.Append(superseded.Id, new StaffingSessionEnded(
                    superseded.Id, StaffingSessionEndReason.ReplacedByNewActivation, now));
            }
            else
            {
                superseded = null;
            }
        }

        // §13.4 — authorization FIRST (no shared transaction with Marten); a
        // failed Marten commit compensates by revoking it again.
        var application = await applicationManager.FindByClientIdAsync(request.ClientId!, ct)
            ?? throw new InvalidOperationException("The application cannot be found.");
        var clientPk = await applicationManager.GetIdAsync(application, ct)
            ?? throw new InvalidOperationException("The application has no id.");
        var authorization = await authorizationManager.CreateAsync(
            principal: principal,
            subject: position.Id.ToString(),
            client: clientPk,
            type: AuthorizationTypes.AdHoc,
            scopes: principal.GetScopes(),
            cancellationToken: ct);
        var authorizationId = await authorizationManager.GetIdAsync(authorization, ct)
            ?? throw new InvalidOperationException("The staffing authorization has no id.");

        session.Events.StartStream<StaffingSession>(sessionId, new StaffingSessionStartedV2(
            sessionId, positionId, terminal.Id, evidence,
            terminal.DpopJkt, authorizationId, now, absoluteExpiresAt));
        terminalStream.AppendOne(new TerminalStaffingSessionActivated(terminal.Id, sessionId, now));
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception e)
        {
            await grantRevoker.RevokeAuthorizationByIdAsync(authorizationId, CancellationToken.None);
            if (e is JasperFx.ConcurrencyException)
                return Refuse("Another activation is in progress on this terminal; please retry.");
            throw;
        }

        // The replaced session's device is cut off NOW (reference tokens die
        // with their authorization), not at its next refresh.
        if (superseded is not null && !string.IsNullOrEmpty(superseded.OAuthAuthorizationId))
            await grantRevoker.RevokeAuthorizationByIdAsync(superseded.OAuthAuthorizationId, ct);

        // MG-FT-09 (§17) — consumer notifications: the new shift, and the end
        // of the one it replaced. No person data (§17.2).
        await bus.PublishAsync(new PositionStaffingSessionStarted(
            positionId, terminal.Id, sessionId, now, absoluteExpiresAt));
        if (superseded is not null)
            await bus.PublishAsync(SupersededSessionEnded(superseded, now));

        principal.SetAuthorizationId(authorizationId);
        return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    // ──────────────────── MG-FT-06 staffing refresh (§14) ─────────────────────

    /// <summary>
    /// The staffing-chain refresh (plan §14): re-validates the WHOLE trust
    /// chain on every refresh (§14.3 — session, authorization, position,
    /// terminal, client link, device key, activating user, passkey, grant)
    /// and re-issues the position principal with the SAME
    /// <c>staffing_session_id</c> and <c>auth_time</c> (§14.4) — no new
    /// WebAuthn ceremony, and the refresh lifetime is clamped to the
    /// session's absolute end, which never moves. A business session end
    /// (ended/expired/de-authorized) answers <c>interaction_required</c> /
    /// <c>staffing_required</c> (§14.5): the consumer must lock and demand a
    /// fresh tap, never silently retry.
    /// </summary>
    private static async Task<IResult> ExchangeStaffingRefreshAsync(
        HttpContext httpContext,
        OpenIddictRequest request,
        ClaimsPrincipal tokenPrincipal,
        AppSettings settings,
        IDocumentSession session,
        IOpenIddictScopeManager scopeManager,
        IPermissionService permissionService,
        ActivationProofRegistry activationProofs,
        IOAuthGrantRevoker grantRevoker,
        IStaffingRevoker staffingRevoker,
        Wolverine.IMessageBus bus)
    {
        static IResult Refuse(string description) =>
            ForbidNativeGrant(Errors.InvalidGrant, description);
        static IResult RequireStaffing() =>
            ForbidNativeGrant(Errors.InteractionRequired, "staffing_required");

        var ct = httpContext.RequestAborted;

        if (!settings.Features.PositionTerminals)
            return Refuse("Position terminals are not enabled.");
        if (!request.IsRefreshTokenGrantType())
            return Refuse("The token is no longer valid.");

        // §14.3 checks 1–2 — the session behind the token, still active.
        if (!Guid.TryParse(tokenPrincipal.GetClaim(Claims.Subject), out var positionId) ||
            !Guid.TryParse(tokenPrincipal.GetClaim(PositionTokenClaimTypes.TerminalId), out var terminalId) ||
            !Guid.TryParse(tokenPrincipal.GetClaim(PositionTokenClaimTypes.StaffingSessionId), out var sessionId))
        {
            return Refuse("The token is no longer valid.");
        }

        var staffing = await session.LoadAsync<StaffingSession>(sessionId, ct);
        if (staffing is null ||
            staffing.PositionPrincipalId != positionId ||
            staffing.TerminalEnrollmentId != terminalId)
        {
            return Refuse("The token is no longer valid.");
        }
        if (staffing.Status != StaffingSessionStatus.Active)
            return RequireStaffing();

        // §14.3 check 3 — absolute end reached ⇒ end the session NOW (lazy
        // expiry, §15.4 row "StaffingSession abgelaufen"): Ended(Expired)
        // event, terminal pointer cleared when still ours, authorization
        // revoked — then demand a fresh tap.
        var now = DateTimeOffset.UtcNow;
        if (staffing.AbsoluteExpiresAt <= now)
        {
            session.Events.Append(staffing.Id, new StaffingSessionEnded(
                staffing.Id, StaffingSessionEndReason.Expired, now));
            var expiredTerminalStream = await session.Events.FetchForWriting<TerminalEnrollment>(terminalId, ct);
            if (expiredTerminalStream.Aggregate?.ActiveStaffingSessionId == staffing.Id)
            {
                expiredTerminalStream.AppendOne(new TerminalStaffingSessionCleared(
                    terminalId, staffing.Id, now));
            }
            try
            {
                await session.SaveChangesAsync(ct);
            }
            catch (JasperFx.ConcurrencyException)
            {
                // A racing tap/refresh already moved the terminal — the
                // session end will be (or was) handled there; still refuse.
            }
            await grantRevoker.RevokeAuthorizationByIdAsync(staffing.OAuthAuthorizationId, CancellationToken.None);
            await bus.PublishAsync(new PositionStaffingSessionEnded(
                positionId, terminalId, staffing.Id, StaffingSessionEndReason.Expired, now));
            return RequireStaffing();
        }

        // §14.3 check 4 — the refresh token must belong to exactly this
        // session's authorization.
        if (!string.Equals(tokenPrincipal.GetAuthorizationId(), staffing.OAuthAuthorizationId, StringComparison.Ordinal))
            return Refuse("The token is no longer valid.");

        // §14.3 checks 5–7 — position alive + terminal use on; slot Active
        // and still owned by this session.
        var position = await session.LoadAsync<PositionPrincipal>(positionId, ct);
        // G-B4-04 — the refresh is the backstop for a missed or raced cascade: an
        // inactive position ends the shift like a deleted one (the tap already checks it).
        if (position is null || position.IsDeleted || !position.IsActive || !position.TerminalPolicy.Enabled)
        {
            await staffingRevoker.EndSessionAsync(
                staffing.Id, StaffingSessionEndReason.PositionDisabled, ct);
            return RequireStaffing();
        }

        // G-B4-04 — a staffing lifetime the policy shortened since the tap applies now:
        // the shift ends at the earlier of its stored end and its start plus the current
        // lifetime. A shift already past that ends here.
        var currentLifetime = position.TerminalPolicy.StaffingSessionLifetime;
        if (currentLifetime > position.TerminalPolicy.MaximumStaffingSessionLifetime)
            currentLifetime = position.TerminalPolicy.MaximumStaffingSessionLifetime;
        var shiftEnd = staffing.StartedAt + currentLifetime < staffing.AbsoluteExpiresAt
            ? staffing.StartedAt + currentLifetime
            : staffing.AbsoluteExpiresAt;
        if (shiftEnd <= now)
        {
            await staffingRevoker.EndSessionAsync(
                staffing.Id, StaffingSessionEndReason.PolicyTightened, ct);
            return RequireStaffing();
        }

        var terminal = await session.LoadAsync<TerminalEnrollment>(terminalId, ct);
        if (terminal is null || terminal.Status != TerminalEnrollmentStatus.Active)
        {
            await staffingRevoker.EndSessionAsync(
                staffing.Id, StaffingSessionEndReason.TerminalDisabled, ct);
            return RequireStaffing();
        }
        if (terminal.ActiveStaffingSessionId != staffing.Id)
            return RequireStaffing();

        var evidence = staffing.GetActivationEvidence();
        var realm = await session.LoadAsync<RealmSettingsDoc>(RealmSettingsDoc.SingletonId, ct);
        var requiredProof = realm?.PositionSecurity?.RequiredProofCapabilities ?? ProofCapability.None;
        var requiredBinding = realm?.PositionSecurity?.RequiredBindingCapabilities ?? BindingCapability.None;
        activationProofs.TryGet(evidence.MethodId, out var activationProof);
        var policyValid =
            terminal.EffectiveAllowedPositionIds.Contains(positionId) &&
            position.TerminalPolicy.AllowedActivationProofs.Contains(evidence.MethodId, StringComparer.Ordinal) &&
            position.TerminalPolicy.AllowedDeviceBindings.Contains(evidence.Binding, StringComparer.Ordinal) &&
            string.Equals(terminal.Binding, evidence.Binding, StringComparison.Ordinal) &&
            PositionTerminalSecurity.ProofMeetsFloor(evidence.MethodId, requiredProof) &&
            PositionTerminalSecurity.BindingMeetsFloor(evidence.Binding, requiredBinding) &&
            activationProof is not null;
        if (!policyValid)
        {
            await staffingRevoker.EndSessionAsync(
                staffing.Id, StaffingSessionEndReason.PolicyTightened, ct);
            return RequireStaffing();
        }

        // §14.3 check 8 — the client is still the slot's own, fully linked.
        var state = await session.Query<OAuthApplicationState>()
            .FirstOrDefaultAsync(x => x.ClientId == request.ClientId && !x.IsDeleted, ct);
        if (state is null ||
            state.ManagedTerminalEnrollmentId != terminal.Id ||
            terminal.OAuthApplicationId != state.Id ||
            !string.Equals(terminal.ClientId, request.ClientId, StringComparison.Ordinal))
        {
            return Refuse("The client does not own this terminal slot.");
        }

        if (string.Equals(terminal.Binding, DeviceBindingIds.Dpop, StringComparison.Ordinal))
        {
        // §14.3 check 9 — proof-of-possession for THIS request, in-endpoint
        // (pipeline handlers run only after SignIn): proof key ≡ session key
        // ≡ terminal key.
        var proofHeader = httpContext.Request.Headers[DpopConstants.HeaderName];
        if (proofHeader.Count != 1)
            return Refuse("A DPoP proof is required.");
        var htu = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}{httpContext.Request.Path}";
        var proof = DpopProofValidator.Validate(
            proofHeader.ToString(), httpContext.Request.Method, htu, now);
        if (!proof.IsValid ||
            !string.Equals(proof.Jkt, staffing.DpopJkt, StringComparison.Ordinal) ||
            !string.Equals(proof.Jkt, terminal.DpopJkt, StringComparison.Ordinal))
        {
            return Refuse("The DPoP proof key does not match this staffing session's key.");
        }
        }

        // Proof-specific credential/grant validity is adapter-owned. This is
        // the durable fail-closed backstop for a missed best-effort cascade.
        if (!await activationProof!.RevalidateAsync(evidence, position, ct))
        {
            await staffingRevoker.EndSessionAsync(
                staffing.Id, StaffingSessionEndReason.ActivationCredentialInvalidated, ct);
            return RequireStaffing();
        }

        // §14.3 check 13 + §14.4 — re-issue the SAME session identity with
        // freshly computed scopes/permissions; auth_time is the ORIGINAL tap.
        var authTime = long.TryParse(tokenPrincipal.GetClaim(Claims.AuthenticationTime), out var unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix)
            : staffing.StartedAt;
        var principal = StaffingPrincipal.Create(position, terminal, staffing.Id, authTime, evidence.MethodId);

        var scopes = tokenPrincipal.GetScopes();
        principal.SetScopes(scopes);
        var resources = await scopeManager.ListResourcesAsync(scopes, ct).ToListAsync(ct);
        principal.SetResources(resources);
        var resourceAccess = await BuildResourceAccessAsync(
            positionId, resources, wantsRoles: true, wantsPermissions: true, session, permissionService);
        if (resourceAccess is not null)
        {
            principal.SetClaim("resource_access", JsonSerializer.SerializeToElement(resourceAccess));
        }
        principal.SetDestinations(_ => [Destinations.AccessToken]);

        // §14.4 — the chain can never outlive the shift: the rotated refresh
        // token's lifetime is exactly the time to the shift's end, and the access
        // token ends with it too (G-B4-04), at most ten minutes.
        var remaining = shiftEnd - now;
        principal.SetAccessTokenLifetime(remaining < TimeSpan.FromMinutes(10) ? remaining : TimeSpan.FromMinutes(10));
        principal.SetRefreshTokenLifetime(remaining);
        principal.SetAuthorizationId(staffing.OAuthAuthorizationId);

        // §14.3 check 14 — rotation + reuse detection are OpenIddict's stock
        // pipeline (RedeemTokenEntry + Protection.ValidateTokenEntry).
        return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    // ─────────────────────────── ADR-0010 native grants ───────────────────────

    /// <summary>Uniform OAuth error for the native grants — mirrors the local
    /// <c>ForbidInvalidGrant</c> but takes the error code too (factor failures
    /// use <c>invalid_grant</c>; a disabled realm uses <c>unsupported_grant_type</c>).</summary>
    /// <summary>
    /// G-B4-03 — the token request's DPoP decision (proof, nonce, replay, client policy), made now
    /// instead of in the sign-in pipeline after the endpoint has committed its state. The pipeline
    /// handler later reuses the same decision for this request.
    /// </summary>
    private static async Task<IResult?> DpopGateRefusalAsync(
        HttpContext httpContext, OpenIddictRequest request, string htu, CancellationToken ct)
    {
        var outcome = await httpContext.RequestServices
            .GetRequiredService<Modgud.Infrastructure.OpenIddict.Dpop.IDpopTokenRequestGate>()
            .EvaluateAsync(httpContext, request.ClientId, htu, ct);
        return outcome.Rejected ? ForbidNativeGrant(outcome.Error!, outcome.Description!) : null;
    }

    private static IResult ForbidNativeGrant(string error, string description) =>
        Results.Forbid(
            new AuthenticationProperties(new Dictionary<string, string?>
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
            }),
            new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });

    /// <summary>Reads the effective (App ⊕ realm) native-grant settings for the
    /// request (ADR-0011). Client_id-time: the App comes from the Host pin when
    /// present, else the calling client's single App binding. Returns the settings
    /// ONLY when the master flag is on; null otherwise (never-configured reads as
    /// disabled).</summary>
    private static async Task<NativeGrantSettings?> LoadNativeGrantSettingsAsync(
        IApplicationSettingsResolver settingsResolver, HttpContext httpContext, string? clientId, CancellationToken ct)
    {
        var settings = await settingsResolver.ResolveForRequestAsync(httpContext, clientId, ct);
        return settings.NativeGrants is { Enabled: true } ng ? ng : null;
    }

    /// <summary>
    /// ADR 0025 §7/§8 — what a native sign-in still owes after its first factor. The
    /// target App (the client's, or the requested resource's) and the user's own second
    /// factor decide; a <c>totp_code</c> sent along is verified and counted. Returns the
    /// proven factors when the sign-in is complete, otherwise the error response:
    /// <c>mfa_required</c> with an <c>mfa_token</c> to continue (natively with the second
    /// factor, or in the browser), or <c>interaction_required</c> when a second factor
    /// must first be set up. Called AFTER the first factor verified, so the answer is not
    /// a user-existence oracle.
    /// </summary>
    private static async Task<(IResult? Error, IReadOnlyDictionary<string, DateTimeOffset> Factors)> CompleteNativeSignInAsync(
        ApplicationUser user,
        OpenIddictRequest request,
        UserManager<ApplicationUser> userManager,
        HttpContext httpContext,
        IReadOnlyDictionary<string, DateTimeOffset> proven,
        CancellationToken ct)
    {
        var factors = new Dictionary<string, DateTimeOffset>(proven, StringComparer.Ordinal);

        var totp = ((string?)request.GetParameter("totp_code"))?.Replace(" ", "").Replace("-", "");
        if (!string.IsNullOrEmpty(totp))
        {
            var valid = user.TwoFactorEnabled && await userManager.VerifyTwoFactorTokenAsync(
                user, userManager.Options.Tokens.AuthenticatorTokenProvider, totp);
            if (!valid)
                return (ForbidNativeGrant(Errors.InvalidGrant, "The two-factor code is invalid."), factors);
            factors[SignInMethods.Totp] = DateTimeOffset.UtcNow;
        }

        var requirements = httpContext.RequestServices.GetRequiredService<ISignInRequirementService>();
        var target = await requirements.ResolveTargetAsync(request.ClientId, request.GetResources(), ct);
        var decision = await requirements.EvaluateAsync(
            user, target, factors, SignInSurface.Native, startSetupGrace: true, ct);

        switch (decision.Outcome)
        {
            case SignInOutcome.Satisfied:
                return (null, factors);
            case SignInOutcome.NeedSecondFactor:
                var token = await httpContext.RequestServices.GetRequiredService<IMfaContinuationService>()
                    .IssueAsync(user.Id, request.ClientId!, factors, ct);
                var parameters = new Dictionary<string, object?>
                {
                    ["mfa_token"] = token,
                    ["mfa_methods"] = string.Join(' ', decision.SecondFactors),
                };
                if (decision.BrowserOnlyFactors.Count > 0)
                    parameters["mfa_browser_methods"] = string.Join(' ', decision.BrowserOnlyFactors);
                return (Results.Forbid(
                    new AuthenticationProperties(
                        new Dictionary<string, string?>
                        {
                            [OpenIddictServerAspNetCoreConstants.Properties.Error] = "mfa_required",
                            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                                "A second factor is required. Redeem mfa_token with it, or start the authorization request with mfa_token to continue in the browser.",
                        },
                        parameters),
                    new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme }), factors);
            default:
                return (ForbidNativeGrant(Errors.InteractionRequired,
                    "This application requires a second factor that is not set up yet; sign in through the browser to set one up."), factors);
        }
    }

    /// <summary>ADR 0025 §8 — continue a native sign-in from an <c>mfa_token</c>: the
    /// factors it carries replace the grant's own first factor. Null when the request
    /// carries no token; an error result when the token is not valid for this client.</summary>
    private static async Task<(IResult? Error, ApplicationUser? User, IReadOnlyDictionary<string, DateTimeOffset>? Factors)>
        TryContinueNativeSignInAsync(
            OpenIddictRequest request,
            HttpContext httpContext,
            UserManager<ApplicationUser> userManager,
            SignInManager<ApplicationUser> signInManager,
            CancellationToken ct)
    {
        var mfaToken = (string?)request.GetParameter("mfa_token");
        if (string.IsNullOrWhiteSpace(mfaToken)) return (null, null, null);

        var continuation = await httpContext.RequestServices.GetRequiredService<IMfaContinuationService>()
            .RedeemAsync(mfaToken, request.ClientId, ct);
        var user = continuation is null ? null : await userManager.FindByIdAsync(continuation.UserId.ToString());
        if (continuation is null || user is null || !user.IsActive || user.IsDeleted || !await signInManager.CanSignInAsync(user))
            return (ForbidNativeGrant(Errors.InvalidGrant, "The mfa_token is invalid or expired."), null, null);
        return (null, user, continuation.Factors);
    }

    /// <summary>Shared token-mint pipeline for the native grants: builds the same
    /// ClaimsPrincipal the code/refresh grant builds (sub, scopes, destinations,
    /// security stamp — so the refresh-time OAUTH-07 kill-switch applies), bakes
    /// federated resource_access, ensures a permanent (subject, client)
    /// authorization (parity with AuthorizeAsync) and applies the short native
    /// access-token TTL before the cookieless SignIn that mints the tokens.</summary>
    private static async Task<IResult> IssueNativeGrantAsync(
        ApplicationUser user,
        OpenIddictRequest request,
        IOpenIddictScopeManager scopeManager,
        UserManager<ApplicationUser> userManager,
        IOpenIddictApplicationManager applicationManager,
        IOpenIddictAuthorizationManager authorizationManager,
        IDocumentSession session,
        IPermissionService permissionService,
        IClientSessionService clientSessionService,
        HttpContext httpContext,
        NativeGrantSettings nativeSettings,
        IReadOnlyDictionary<string, DateTimeOffset> factors)
    {
        // ADR 0027 — every native grant ends here. Session groups come from an external
        // provider's browser sign-in, so there are none.
        var appAccess = await EvaluateAppAccessAsync(
            httpContext, user.Id, source: null, request.ClientId, request.GetScopes(), request.GetResources());
        if (appAccess.IsDenied)
        {
            RecordAppAccessDenied(httpContext, user.Id, request.ClientId, "native");
            return ForbidNativeGrant(Errors.AccessDenied, AppAccessDeniedDescription);
        }
        DropDeniedResources(request, appAccess);

        // userManager (NOT a plain session load) so the security stamp is
        // populated on the principal — without it the OAUTH-07 parity check
        // silently no-ops and the minted refresh chain escapes revocation.
        var principal = await CreateClaimsPrincipalAsync(
            user, request, scopeManager,
            scopeOverrides: appAccess.WithoutDeniedScopes(request.GetScopes()).ToList(),
            userManager, cookiePrincipal: null);
        DropDeniedApps(principal, appAccess);
        ApplySignInClaims(principal, factors);

        await BakeFederatedResourceAccessAsync(principal, user.Id, request, session, permissionService);

        // Each native device/login gets its own ad-hoc authorization. Consent is
        // still represented by the permanent authorization created by the web
        // flow; this authorization is solely the independently revocable token
        // family root for one ClientSession.
        var application = await applicationManager.FindByClientIdAsync(request.ClientId!)
            ?? throw new InvalidOperationException("The application cannot be found.");

        var subject = user.Id.ToString();
        var clientPk = await applicationManager.GetIdAsync(application) ?? string.Empty;
        var authorization = await authorizationManager.CreateAsync(
            principal: principal, subject: subject, client: clientPk,
            type: AuthorizationTypes.AdHoc, scopes: principal.GetScopes());
        var authorizationId = await authorizationManager.GetIdAsync(authorization)
            ?? throw new InvalidOperationException("The client-session authorization has no id.");
        principal.SetAuthorizationId(authorizationId);

        if (principal.HasScope(Scopes.OfflineAccess))
        {
            var clientSession = await clientSessionService.CreateAsync(
                new CreateClientSessionRequest(
                    user.Id,
                    request.ClientId!,
                    clientPk,
                    authorizationId,
                    await applicationManager.GetDisplayNameAsync(application),
                    httpContext.Connection.RemoteIpAddress?.ToString(),
                    httpContext.Request.Headers.UserAgent.ToString()),
                httpContext.RequestAborted);
            principal.SetClaim(SessionClaimTypes.ClientSessionId, clientSession.Id.ToString());
            // ADR 0021 — a native session's sid is its ClientSession id.
            principal.SetClaim(SessionClaimTypes.Sid, clientSession.Id.ToString());
        }

        // ADR-0010 — short JWT access TTL for native clients (per-realm tunable,
        // validated at write time). Clamp defensively so even a settings doc
        // written outside the validated patch path can never mint an unbounded /
        // zero-lifetime JWT — the short TTL is the only bound on a non-revocable
        // JWT access token. The refresh token stays a revocable reference token.
        principal.SetAccessTokenLifetime(
            ClampLifetime(nativeSettings.AccessTokenLifetime, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(60)));
        if (principal.HasScope(Scopes.OfflineAccess))
        {
            var clientSessionPolicy = await clientSessionService.ResolvePolicyAsync(
                request.ClientId!, httpContext.RequestAborted);
            principal.SetRefreshTokenLifetime(clientSessionPolicy.IdleLifetime);
        }

        return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    private static TimeSpan ClampLifetime(TimeSpan value, TimeSpan min, TimeSpan max) =>
        value < min ? min : value > max ? max : value;

    /// <summary>Uniform <c>invalid_grant</c> for a native-grant FACTOR failure,
    /// with a 100-300ms jitter so the response time carries no email-existence
    /// signal (an unknown email returns without the extra challenge-load work a
    /// known email does; the jitter dominates that sub-millisecond delta). Mirrors
    /// the anti-timing discipline of the magic-link / native OTP request endpoints.</summary>
    private static async Task<IResult> ForbidFactorFailureAsync(string description)
    {
#pragma warning disable CA5394, SCS0005
        await Task.Delay(Random.Shared.Next(100, 300));
#pragma warning restore CA5394, SCS0005
        return ForbidNativeGrant(Errors.InvalidGrant, description);
    }

    /// <summary><c>urn:cocoar:otp</c> — verify an email + one-time code (reusing
    /// <see cref="IEmailOtpService.VerifyOtpAsync"/>) and mint tokens. Every proof
    /// failure returns the SAME <c>invalid_grant</c> "Invalid or expired code."
    /// with a uniform jitter — anti-enumeration on both the body AND timing
    /// channels (an unknown email skips the extra challenge-load work a known one
    /// does). The per-client (client_id-partitioned) token-endpoint rate limit
    /// bounds brute force.</summary>
    private static async Task<IResult> ExchangeNativeOtpAsync(
        OpenIddictRequest request,
        HttpContext httpContext,
        IApplicationSettingsResolver settingsResolver,
        IDocumentSession session,
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        IOpenIddictScopeManager scopeManager,
        IOpenIddictApplicationManager applicationManager,
        IOpenIddictAuthorizationManager authorizationManager,
        IPermissionService permissionService,
        IClientSessionService clientSessionService,
        IEmailOtpService emailOtpService,
        CancellationToken ct)
    {
        var nativeSettings = await LoadNativeGrantSettingsAsync(settingsResolver, httpContext, request.ClientId, ct);
        if (nativeSettings is null)
            return ForbidNativeGrant(Errors.UnsupportedGrantType, "This grant type is not enabled for this realm.");
        if (string.IsNullOrEmpty(request.ClientId))
            return ForbidNativeGrant(Errors.InvalidClient, "client_id is required.");

        // ADR 0025 §8 — a second factor completing an earlier native sign-in.
        var continued = await TryContinueNativeSignInAsync(request, httpContext, userManager, signInManager, ct);
        if (continued.Error is not null) return continued.Error;
        if (continued.User is not null)
            return await FinishNativeSignInAsync(
                continued.User, continued.Factors!, request, httpContext, scopeManager, userManager, applicationManager,
                authorizationManager, session, permissionService, clientSessionService, nativeSettings, ct);

        // ADR 0025 — whether an e-mail code is a sign-in method is the target App's call.
        var otpTarget = await httpContext.RequestServices.GetRequiredService<ISignInRequirementService>()
            .ResolveTargetAsync(request.ClientId, request.GetResources(), ct);
        if (!otpTarget.Policy.EmailCode)
            return ForbidNativeGrant(Errors.UnsupportedGrantType, "E-mail code sign-in is not enabled for this application.");

        var email = request.Username;
        var code = (string?)request.GetParameter("otp_code");
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(code))
            return await ForbidFactorFailureAsync("Invalid or expired code.");

        // Store-backed lookup so the security stamp is populated (see IssueNativeGrantAsync).
        var user = await userManager.FindByEmailAsync(email);
        if (user is null)
        {
            // ADR 0018 — no account yet: the code may prove a pending registration,
            // which creates the user (confirmed) exactly once in the same unit of work.
            // Every failure stays the uniform factor failure (anti-enumeration).
            var registrationPipeline = httpContext.RequestServices
                .GetRequiredService<Modgud.Authentication.Registration.IRegistrationPipeline>();
            var proved = await registrationPipeline.ProveCodeAsync(email, code, ct);
            if (proved.IsError)
                return await ForbidFactorFailureAsync("Invalid or expired code.");
            user = await userManager.FindByIdAsync(proved.Value.User.Id.ToString());
            if (user is null)
                return await ForbidFactorFailureAsync("Invalid or expired code.");
        }
        else
        {
            // Defence-in-depth: native email-OTP is a PRIMARY factor, so a confirmed
            // mailbox is required at the minting site too (not only at the request
            // endpoint). Legacy exception: a passwordless, still-unconfirmed account
            // created by the pre-ADR-0018 JIT path may still redeem its registration
            // code here and is confirmed on success (such accounts are reaped after
            // 7 days). A password-bearing unconfirmed account must verify via the web
            // link (never gets a native code issued, and is rejected here as before).
            var isPasswordlessRegistration = !user.EmailConfirmed && string.IsNullOrEmpty(user.PasswordHash);
            if (!user.EmailConfirmed && !isPasswordlessRegistration)
                return await ForbidFactorFailureAsync("Invalid or expired code.");

            // ADR 0026 — a test account with a fixed code signs in with that code.
            var fixedCode = await httpContext.RequestServices
                .GetRequiredService<Modgud.Authentication.TestAccounts.ITestAccountService>()
                .VerifyFixedEmailCodeAsync(user, code, httpContext.Connection.RemoteIpAddress?.ToString(), request.ClientId, ct);
            if (fixedCode == Modgud.Authentication.TestAccounts.FixedEmailCodeResult.Rejected)
                return await ForbidFactorFailureAsync("Invalid or expired code.");
            if (fixedCode == Modgud.Authentication.TestAccounts.FixedEmailCodeResult.NotApplicable)
            {
                var verify = await emailOtpService.VerifyOtpAsync(user.Id, code, ct);
                if (verify.IsError)
                    return await ForbidFactorFailureAsync("Invalid or expired code.");
            }

            if (!user.EmailConfirmed)
            {
                user.EmailConfirmed = true;
                session.Store(user);
                session.Events.Append(user.Id, new Modgud.Domain.Users.Events.UserUpdatedEvent(
                    Id: user.Id, Firstname: default, Lastname: default, Acronym: default, Email: default));
                await session.SaveChangesAsync(ct);
            }
        }

        if (!await signInManager.CanSignInAsync(user) || !user.IsActive || user.IsDeleted)
            return ForbidNativeGrant(Errors.InvalidGrant, "The account cannot sign in.");

        // Second factor only after the primary factor proved possession.
        return await FinishNativeSignInAsync(
            user, new Dictionary<string, DateTimeOffset> { [SignInMethods.Email] = DateTimeOffset.UtcNow },
            request, httpContext, scopeManager, userManager, applicationManager,
            authorizationManager, session, permissionService, clientSessionService, nativeSettings, ct);
    }

    /// <summary>ADR 0025 — complete a native sign-in whose first factor is proven: settle
    /// the second factor (<see cref="CompleteNativeSignInAsync"/>), then mint tokens that
    /// record what was proven.</summary>
    private static async Task<IResult> FinishNativeSignInAsync(
        ApplicationUser user,
        IReadOnlyDictionary<string, DateTimeOffset> proven,
        OpenIddictRequest request,
        HttpContext httpContext,
        IOpenIddictScopeManager scopeManager,
        UserManager<ApplicationUser> userManager,
        IOpenIddictApplicationManager applicationManager,
        IOpenIddictAuthorizationManager authorizationManager,
        IDocumentSession session,
        IPermissionService permissionService,
        IClientSessionService clientSessionService,
        NativeGrantSettings nativeSettings,
        CancellationToken ct)
    {
        var (error, factors) = await CompleteNativeSignInAsync(user, request, userManager, httpContext, proven, ct);
        if (error is not null) return error;
        return await IssueNativeGrantAsync(
            user, request, scopeManager, userManager, applicationManager,
            authorizationManager, session, permissionService, clientSessionService,
            httpContext, nativeSettings, factors);
    }

    /// <summary><c>urn:cocoar:magic</c> — verify a magic-link (user_id + token)
    /// against the single-use <see cref="MagicLinkChallenge"/> and mint tokens.
    /// Mirrors the web /magic-link/login verify (shared hash, single-use delete,
    /// mailbox-proof auto-confirm) minus the cookie SignIn. Uniform
    /// <c>invalid_grant</c> on every proof failure.</summary>
    private static async Task<IResult> ExchangeNativeMagicAsync(
        OpenIddictRequest request,
        HttpContext httpContext,
        IApplicationSettingsResolver settingsResolver,
        IDocumentSession session,
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        IOpenIddictScopeManager scopeManager,
        IOpenIddictApplicationManager applicationManager,
        IOpenIddictAuthorizationManager authorizationManager,
        IPermissionService permissionService,
        IClientSessionService clientSessionService,
        CancellationToken ct)
    {
        var nativeSettings = await LoadNativeGrantSettingsAsync(settingsResolver, httpContext, request.ClientId, ct);
        if (nativeSettings is null)
            return ForbidNativeGrant(Errors.UnsupportedGrantType, "This grant type is not enabled for this realm.");
        if (string.IsNullOrEmpty(request.ClientId))
            return ForbidNativeGrant(Errors.InvalidClient, "client_id is required.");

        var continued = await TryContinueNativeSignInAsync(request, httpContext, userManager, signInManager, ct);
        if (continued.Error is not null) return continued.Error;
        if (continued.User is not null)
            return await FinishNativeSignInAsync(
                continued.User, continued.Factors!, request, httpContext, scopeManager, userManager, applicationManager,
                authorizationManager, session, permissionService, clientSessionService, nativeSettings, ct);

        var uidRaw = (string?)request.GetParameter("user_id");
        var token = (string?)request.GetParameter("magic_token");
        if (!Guid.TryParse(uidRaw, out var userId) || string.IsNullOrWhiteSpace(token))
            return ForbidNativeGrant(Errors.InvalidGrant, "Invalid or expired link.");

        var hash = MagicLinkChallenge.HashToken(token);
        // IsConsumed must be checked HERE too, not just in the web flow: the web
        // redemption marks the challenge consumed rather than deleting it (so the
        // version-checked Store can win the concurrency race), which left a link
        // already used in the browser still redeemable through this native grant.
        var challenge = await session.Query<MagicLinkChallenge>()
            .FirstOrDefaultAsync(c => c.UserId == userId && c.TokenHash == hash, ct);
        if (challenge is null || challenge.IsExpired || challenge.IsConsumed)
        {
            if (challenge is not null) { session.Delete(challenge); await session.SaveChangesAsync(ct); }
            return ForbidNativeGrant(Errors.InvalidGrant, "Invalid or expired link.");
        }

        // Store-backed lookup so the security stamp is populated.
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null || !await signInManager.CanSignInAsync(user) || !user.IsActive || user.IsDeleted)
        {
            session.Delete(challenge);
            await session.SaveChangesAsync(ct);
            return ForbidNativeGrant(Errors.InvalidGrant, "Invalid or expired link.");
        }

        // A consumed magic link proves mailbox control — auto-confirm (parity
        // with the web flow) + push the SignalR projection refresh.
        if (!user.EmailConfirmed)
        {
            user.EmailConfirmed = true;
            session.Store(user);
            session.Events.Append(user.Id, new Modgud.Domain.Users.Events.UserUpdatedEvent(
                Id: user.Id, Firstname: default, Lastname: default, Acronym: default, Email: default));
        }

        // The link is single-use: consume it before the second factor is settled, so
        // a known-good link cannot be reused to brute-force the TOTP. A still-owed
        // second factor continues through the mfa_token (ADR 0025 §8). B5-01 / EG-09:
        // consume with a version-checked Store of ConsumedAt like the web redemption —
        // Marten does not version-check deletes, so two overlapping native redemptions
        // would both delete-and-proceed and each mint tokens.
        challenge.ConsumedAt = DateTimeOffset.UtcNow;
        session.Store(challenge);
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (JasperFx.ConcurrencyException)
        {
            return ForbidNativeGrant(Errors.InvalidGrant, "Invalid or expired link.");
        }

        return await FinishNativeSignInAsync(
            user, new Dictionary<string, DateTimeOffset> { [SignInMethods.Email] = DateTimeOffset.UtcNow },
            request, httpContext, scopeManager, userManager, applicationManager,
            authorizationManager, session, permissionService, clientSessionService, nativeSettings, ct);
    }

    /// <summary><c>urn:cocoar:passkey</c> — verify a WebAuthn assertion against a
    /// server-side ceremony (issued by <c>POST /connect/passkey/begin</c>) and mint
    /// tokens. The ceremony is single-use (consumed before verifying so a captured
    /// id can't be replayed). A UserVerification passkey is itself multi-factor
    /// (device possession + biometric/PIN), so — unlike the otp/magic grants — this
    /// does NOT additionally demand a totp_code. Uniform jittered <c>invalid_grant</c>
    /// on every proof failure.</summary>
    private static async Task<IResult> ExchangeNativePasskeyAsync(
        OpenIddictRequest request,
        HttpContext httpContext,
        IApplicationSettingsResolver settingsResolver,
        IDocumentSession session,
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        IOpenIddictScopeManager scopeManager,
        IOpenIddictApplicationManager applicationManager,
        IOpenIddictAuthorizationManager authorizationManager,
        IPermissionService permissionService,
        IClientSessionService clientSessionService,
        RealmScopedFido2Factory fido2Factory,
        RpIdResolver rpIdResolver,
        CancellationToken ct)
    {
        var nativeSettings = await LoadNativeGrantSettingsAsync(settingsResolver, httpContext, request.ClientId, ct);
        if (nativeSettings is null)
            return ForbidNativeGrant(Errors.UnsupportedGrantType, "This grant type is not enabled for this realm.");
        if (string.IsNullOrEmpty(request.ClientId))
            return ForbidNativeGrant(Errors.InvalidClient, "client_id is required.");
        if ((await settingsResolver.ResolveForRequestAsync(httpContext, request.ClientId, ct))
            .LoginExperience?.InternalLoginEnabled == false)
            return ForbidNativeGrant(Errors.AccessDenied, "Internal login is disabled for this application.");

        var ceremonyRaw = (string?)request.GetParameter("ceremony_id");
        var assertionJson = (string?)request.GetParameter("assertion");
        if (!Guid.TryParse(ceremonyRaw, out var ceremonyId))
            return await ForbidFactorFailureAsync("Invalid or expired passkey ceremony.");

        var ceremony = await session.LoadAsync<PasskeyCeremony>(ceremonyId, ct);
        if (ceremony is null || ceremony.IsExpired || ceremony.IsConsumed)
        {
            if (ceremony is not null && ceremony.IsExpired)
            {
                session.Delete(ceremony);
                await session.SaveChangesAsync(ct);
            }
            return await ForbidFactorFailureAsync("Invalid or expired passkey ceremony.");
        }

        // Single-use: consume ANY presented live ceremony as soon as it resolves —
        // before the assertion-presence check and the verify — so a captured
        // ceremony_id can never be replayed, even when paired with a
        // missing/garbage assertion. This is a VERSION-CHECKED Store of the
        // ConsumedAt marker, not a Delete: Marten does not version-check deletes,
        // so two concurrent redemptions of one ceremony_id would otherwise both
        // proceed and each mint a token. The loser's SaveChangesAsync throws.
        ceremony.ConsumedAt = DateTimeOffset.UtcNow;
        session.Store(ceremony);
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (JasperFx.ConcurrencyException)
        {
            return await ForbidFactorFailureAsync("Invalid or expired passkey ceremony.");
        }

        // ADR-0009 per-client RP-ID: a ceremony begun for a specific client may only
        // be redeemed by that same client. Skipped for a legacy/realm-scoped ceremony
        // (ClientId == null). This keeps token-authorization provenance unambiguous
        // even when two clients legitimately share one RP ID (where the crypto
        // rpIdHash check alone would not distinguish them).
        if (!string.IsNullOrEmpty(ceremony.ClientId)
            && !string.Equals(ceremony.ClientId, request.ClientId, StringComparison.Ordinal))
            return await ForbidFactorFailureAsync("Invalid or expired passkey ceremony.");

        if (string.IsNullOrWhiteSpace(assertionJson))
            return await ForbidFactorFailureAsync("Invalid or expired passkey ceremony.");

        // Rebuild the relying party with EXACTLY the RP ID pinned at begin — never
        // re-resolved — so verify validates against the same RP ID the authenticator
        // signed. PrimaryDomain is the fallback for a legacy/realm-scoped ceremony.
        var primaryDomain = await rpIdResolver.GetPrimaryDomainAsync(ct);
        var activeRpId = string.IsNullOrWhiteSpace(ceremony.RpId) ? primaryDomain : ceremony.RpId;

        // Accept the origin the authenticator actually signed (scoped in
        // BuildConfiguration to this RP-ID's own subdomains) so a per-client RP-ID
        // that is a registrable suffix of the app origin still verifies. Malformed
        // input yields no extra origin; the shared verifier then fails closed.
        string[]? presentedOrigins = null;
        try
        {
            var assertion = JsonSerializer.Deserialize<AuthenticatorAssertionRawResponse>(
                assertionJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (RealmFido2.TryGetClientDataOrigin(assertion?.Response?.ClientDataJson) is { } origin)
                presentedOrigins = [origin];
        }
        catch (JsonException) { /* leave null — verifier fails closed below */ }

        // A native app without a web origin (Android: android:apk-key-hash:<cert hash>) is
        // accepted only when the App of the redeeming client lists its origin for this RP ID — also on a brokered ceremony,
        // where the App's web client redeems what its native app produced.
        var appOrigins = await new PasskeyAppOrigins(settingsResolver).AcceptedAsync(
            session, request.ClientId, activeRpId, presentedOrigins?[0], ct);

        IFido2 fido2;
        try
        {
            fido2 = await fido2Factory.CreateAsync(ct, rpIdOverride: activeRpId, additionalOrigins: presentedOrigins,
                appOrigins: appOrigins);
        }
        catch (RelyingPartyUnavailableException)
        {
            return ForbidNativeGrant(Errors.InvalidGrant, "Passkey sign-in is not available for this realm.");
        }

        AssertionOptions options;
        try
        {
            options = AssertionOptions.FromJson(ceremony.OptionsJson);
        }
        catch
        {
            return await ForbidFactorFailureAsync("Invalid or expired passkey ceremony.");
        }

        // Shared FIDO2 verify — the SAME path the web cookie flow uses (no fork).
        // Resolves + counter-advances the StoredPasskeyCredential, or null on any
        // failure (bad assertion, unknown credential, signature/origin mismatch).
        // Scoped to the active RP ID (ADR-0009): a credential enrolled under another
        // app's RP ID is never even considered here.
        var storedCredential = await PasskeyAssertionVerifier.VerifyAsync(
            fido2, options, assertionJson, session, activeRpId, primaryDomain, ct,
            httpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Modgud.Passkeys"));
        if (storedCredential is null)
            return await ForbidFactorFailureAsync("Passkey verification failed.");

        // Store-backed lookup so the security stamp is populated (see IssueNativeGrantAsync).
        var user = await userManager.FindByIdAsync(storedCredential.UserId.ToString());
        if (user is null || !await signInManager.CanSignInAsync(user) || !user.IsActive || user.IsDeleted)
            return await ForbidFactorFailureAsync("Passkey verification failed.");

        // A UserVerification passkey is multi-factor on its own (the begin endpoint
        // requires UV): nothing further is owed, and the tokens record it (ADR 0025).
        return await IssueNativeGrantAsync(
            user, request, scopeManager, userManager, applicationManager,
            authorizationManager, session, permissionService, clientSessionService,
            httpContext, nativeSettings,
            new Dictionary<string, DateTimeOffset> { [SignInMethods.Passkey] = DateTimeOffset.UtcNow });
    }

    private static async Task<IResult> UserinfoAsync(
        HttpContext httpContext,
        UserManager<ApplicationUser> userManager,
        IPermissionService permissionService,
        IDocumentSession session)
    {
        // OAUTH-15 — defense in depth: explicitly require the openid scope on
        // the access token before serving any user info. The OIDC spec scopes
        // UserInfo to tokens issued under that scope; rejecting here keeps a
        // future bug that lets non-openid tokens past the auth layer from
        // leaking profile data.
        if (!httpContext.User.HasScope(Scopes.OpenId))
        {
            return Results.Challenge(
                new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InsufficientScope,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The 'openid' scope is required for the userinfo endpoint.",
                }),
                new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
        }

        var subject = httpContext.User.GetClaim(Claims.Subject);
        if (string.IsNullOrEmpty(subject))
        {
            return Results.Challenge(
                new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidToken,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The specified access token is invalid.",
                }),
                new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
        }

        var user = await userManager.FindByIdAsync(subject);
        if (user is null)
        {
            // Phase 2C — Service-Account-issued tokens carry the SA's Guid as
            // sub, not an ApplicationUser id. Detect and serve a
            // machine-flavoured response: just sub + name + resource_access,
            // no email/profile claims. UserInfo for M2M is unusual (clients
            // typically don't include the openid scope) but if the request
            // does reach here the SA path is the right answer.
            if (Guid.TryParse(subject, out var saGuid))
            {
                var sa = await session.LoadAsync<ServiceAccount>(saGuid);
                if (sa is not null && !sa.IsDeleted && sa.IsActive)
                {
                    var saClaims = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        [Claims.Subject] = sa.Id.ToString(),
                    };
                    if (httpContext.User.HasScope(Scopes.Profile))
                        saClaims[Claims.Name] = sa.AccountName;

                    var saResourceAccess = await BuildResourceAccessAsync(
                        sa.Id,
                        httpContext.User.GetAudiences().ToList(),
                        httpContext.User.HasScope(Scopes.Roles),
                        httpContext.User.HasScope("permissions"),
                        session, permissionService);
                    if (saResourceAccess is not null)
                        saClaims["resource_access"] = saResourceAccess;

                    return Results.Ok(saClaims);
                }
            }

            return Results.Challenge(
                new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidToken,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The specified access token is bound to an account that no longer exists.",
                }),
                new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
        }

        // Audit #9 — re-check account state before serving identity/authz, mirroring
        // the token-exchange guard (:~291). FindByIdAsync already filters IsDeleted,
        // but a client that opted into JWT access tokens holds a self-validating token
        // with no revocable store doc — so a freshly DEACTIVATED user's unexpired JWT
        // would otherwise keep reading email/profile + resource_access for a full
        // access-token lifetime. (Reference-token clients are already cut off by the
        // revoker; this closes the JWT window.)
        if (!user.IsActive || user.IsDeleted)
        {
            return Results.Challenge(
                new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidToken,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The user account is no longer active.",
                }),
                new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
        }

        var claims = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [Claims.Subject] = user.Id.ToString(),
        };

        if (httpContext.User.HasScope(Scopes.Email) && !string.IsNullOrEmpty(user.Email))
        {
            claims[Claims.Email] = user.Email;
            claims[Claims.EmailVerified] = user.EmailConfirmed;
        }

        if (httpContext.User.HasScope(Scopes.Profile))
        {
            claims[Claims.PreferredUsername] = user.UserName;
            claims[Claims.Name] = GetDisplayName(user);

            if (!string.IsNullOrEmpty(user.Firstname)) claims[Claims.GivenName] = user.Firstname;
            if (!string.IsNullOrEmpty(user.Lastname)) claims[Claims.FamilyName] = user.Lastname;
        }

        // Per-Audience resource_access emission per permission-modell §5.
        // For each aud in the validated access token: resolve the OAuthApi
        // by Name, find the linked App, build a block with the user's
        // bypass-pre-expanded permissions ∩ OAuthApi.PermissionIds, plus
        // roles for that App.
        //
        // Bypass-pre-expansion means: if the user holds realm:admin we
        // emit every concrete catalog string of every reachable App (the
        // realm:admin marker itself doesn't appear); if the user holds a
        // <r>:admin permission we additionally emit every <r>:<a> string
        // present in the App's catalog. Consumers do straight exact-match
        // (`permissions.includes("policy:write")`) and pick up the bypass
        // semantics for free — no PermissionEvaluator port needed on the
        // client side.
        //
        // Per-RS-subset filtering: each audience block is then narrowed to
        // OAuthApi.PermissionIds — the catalog subset the resource server
        // declared as its gating surface. Anything outside that subset is
        // not "this RS's business" and is excluded from the block. This
        // prevents permission strings from one microservice leaking into a
        // sibling's audience block when both belong to the same App but
        // declare disjoint subsets.
        //
        // Audience entries that don't resolve to a registered OAuthApi
        // (e.g. the client_id fallback when no resource= was sent) are
        // silently skipped — authz info is meaningful only in the
        // context of an actual resource server.
        //
        // **Per-scope-per-claim gating.** Each authz array lands only if
        // the client opted in to its scope:
        //   - `scope=roles`       → emits `resource_access[<aud>].roles`
        //   - `scope=permissions` → emits `resource_access[<aud>].permissions`
        // Standard OIDC-style consent: the user sees each scope on the
        // consent screen and can grant/deny independently. A client that
        // never requests either gets a pure-identity UserInfo response
        // (no `resource_access` key at all). Groups stay out — pure
        // IdP-internal per permission-model, no `groups` scope.
        var wantsRoles = httpContext.User.HasScope(Scopes.Roles);
        var wantsPermissions = httpContext.User.HasScope("permissions");
        var audiences = httpContext.User.GetAudiences().ToList();

        // Federation: the federated resource_access (durable ∪ session-derived) is
        // baked into the access token at issuance for both client types (see
        // BakeFederatedResourceAccessAsync) — OpenIddict strips the no-destination
        // carrier from the access token, so it can't be recomputed from the carrier
        // here. Echo the token's own block verbatim so UserInfo and the token agree.
        // For a reference token the block lives in the server-side payload (opaque on
        // the wire); for a JWT it rides the token. The recompute branch is a fallback
        // for tokens that carry no baked block (e.g. minted before v1.1).
        var bakedResourceAccess = httpContext.User.GetClaim("resource_access");
        if (!string.IsNullOrEmpty(bakedResourceAccess))
        {
            claims["resource_access"] =
                System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(bakedResourceAccess);
        }
        else
        {
            var sessionGroupIds = ReadSessionGroupIds(httpContext.User);
            var resourceAccess = await BuildResourceAccessAsync(
                user.Id, audiences, wantsRoles, wantsPermissions, session, permissionService, sessionGroupIds);
            if (resourceAccess is not null)
                claims["resource_access"] = resourceAccess;
        }

        // ADR 0026 — the test-account marker, for every client and scope set.
        if (user.IsTestAccount)
            claims[Modgud.Authentication.TestAccounts.TestAccountClaims.Type] = true;

        return Results.Ok(claims);
    }

    /// <summary>
    /// Per-Audience <c>resource_access</c> emission shared between the
    /// UserInfo endpoint (human tokens) and the token endpoint's
    /// <c>client_credentials</c> branch (Service-Account-managed tokens).
    /// Both consume <see cref="IPermissionService"/> which is principal-id
    /// agnostic, so the same code path produces correct blocks for either.
    ///
    /// <para>Returns <c>null</c> when no audiences resolved to a registered
    /// <see cref="OAuthApiState"/>; the caller suppresses the
    /// <c>resource_access</c> key in that case (no empty object).</para>
    /// </summary>
    private static async Task<Dictionary<string, object>?> BuildResourceAccessAsync(
        Guid principalId,
        IEnumerable<string> audiences,
        bool wantsRoles,
        bool wantsPermissions,
        IDocumentSession session,
        IPermissionService permissionService,
        IReadOnlyCollection<Guid>? sessionGroupIds = null)
    {
        if (!wantsRoles && !wantsPermissions) return null;

        // Federation v1 (decision D): the single union call site. For human
        // UserInfo this carries the session-derived group IDs read off the
        // access-token principal; for the cc-flow + Service-Account paths it is
        // empty, so the union overloads behave identically to the no-arg ones.
        var sessionIds = sessionGroupIds ?? Array.Empty<Guid>();

        var resourceAccess = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var audience in audiences)
        {
            var api = await session.Query<OAuthApiState>()
                .FirstOrDefaultAsync(a => a.Name == audience && !a.IsDeleted && a.Enabled);
            if (api?.AppId is not Guid appId) continue;

            var app = await session.LoadAsync<App>(appId);
            if (app is null || app.IsDeleted) continue;

            var block = new Dictionary<string, object>(StringComparer.Ordinal);

            if (wantsPermissions)
            {
                var rawPermissions = await permissionService.GetUserPermissionsAsync(principalId, app.Slug, sessionIds);
                var expandedPermissions = ExpandBypassTiers(rawPermissions, app);
                var apiPermissions = NarrowToApiSubset(expandedPermissions, api, app);
                block["permissions"] = apiPermissions;
            }

            if (wantsRoles)
            {
                var rolesForApp = await permissionService.GetUserRolesAsync(principalId, app.Slug, sessionIds);
                block["roles"] = rolesForApp.Select(r => r.Name).ToArray();
            }

            if (block.Count > 0)
                resourceAccess[audience] = block;
        }

        return resourceAccess.Count == 0 ? null : resourceAccess;
    }

    /// <summary>
    /// Bypass-pre-expansion: take the raw permission set returned by
    /// <see cref="IPermissionService.GetUserPermissionsAsync"/> and emit
    /// only concrete catalog strings, with bypass tiers expanded:
    /// <list type="bullet">
    ///   <item><c>realm:admin</c> → every <c>App.Permissions[i].ToPermissionString()</c>
    ///   in the App's catalog. The synthetic <c>realm:admin</c> marker
    ///   itself drops out — consumers don't need it.</item>
    ///   <item><c>&lt;r&gt;:admin</c> (which IS a catalog entry) →
    ///   stays in the output, plus every <c>App.Permissions</c> with
    ///   <c>Resource == r</c> is added.</item>
    ///   <item>Any other grant → kept verbatim if it's in the App's
    ///   catalog, dropped otherwise (defensive: stale FKs from a
    ///   removed catalog entry don't leak as orphaned strings).</item>
    /// </list>
    /// Result: a deduped string array of concrete <c>&lt;resource&gt;:&lt;action&gt;</c>
    /// permissions. Consumers do <c>permissions.includes("policy:write")</c>
    /// and get correct bypass semantics for free.
    /// </summary>
    private static string[] ExpandBypassTiers(IReadOnlyList<string> rawPermissions, App app)
    {
        var catalogStrings = app.Permissions
            .Select(p => p.ToPermissionString())
            .ToHashSet(StringComparer.Ordinal);

        var emit = new HashSet<string>(StringComparer.Ordinal);

        // Federation v1 invariant (decision G): realm:admin is hard local-only.
        // This expander receives flat permission strings with no source tag, so it
        // CANNOT distinguish a local realm:admin from an externally-derived one —
        // a session-sourced realm:admin would expand the whole catalog here. The
        // provenance-aware strip therefore lives upstream in
        // PermissionService.GetUserPermissionsAsync (the union overload only adds
        // realm:admin for durable groups); by the time a realm:admin string
        // reaches this method it is guaranteed local. Do NOT relax that.
        //
        // realm:admin trumps everything — emit the whole catalog and stop.
        if (rawPermissions.Contains(PermissionEvaluator.RealmAdminPermission))
        {
            foreach (var s in catalogStrings) emit.Add(s);
            return [.. emit];
        }

        // Non-realm-admin: walk the user's grants. For every <r>:admin we
        // see, also pull in every <r>:<a> in the catalog. Direct grants
        // are kept iff they're in the catalog — orphaned strings (e.g.
        // from a stale projection) drop out.
        foreach (var grant in rawPermissions)
        {
            if (catalogStrings.Contains(grant)) emit.Add(grant);

            var parts = grant.Split(':');
            if (parts.Length == 2 && parts[1] == PermissionEvaluator.AdminAction)
            {
                var resource = parts[0];
                foreach (var entry in app.Permissions.Where(p => p.Resource == resource))
                    emit.Add(entry.ToPermissionString());
            }
        }

        return [.. emit];
    }

    /// <summary>
    /// Narrows the bypass-expanded permission set to the resource-server's
    /// declared subset (<see cref="OAuthApiState.PermissionIds"/>).
    /// Anything outside the subset is excluded — that's the whole point of
    /// the per-RS PermissionIds field: the RS opts in to the slice of the
    /// App catalog it actually gates on, and UserInfo emits exactly that
    /// slice intersected with the user's grants.
    ///
    /// <para>Empty subset = empty emission. A freshly-created
    /// <see cref="OAuthApiState"/> with no PermissionIds set hasn't opted in
    /// to any catalog entries yet, so it gets nothing — the admin must
    /// explicitly tick the catalog entries this RS gates on.</para>
    /// </summary>
    private static string[] NarrowToApiSubset(string[] expandedPermissions, OAuthApiState api, App app)
    {
        if (api.PermissionIds.Count == 0) return Array.Empty<string>();

        var apiSubsetStrings = app.Permissions
            .Where(p => api.PermissionIds.Contains(p.Id))
            .Select(p => p.ToPermissionString())
            .ToHashSet(StringComparer.Ordinal);

        return expandedPermissions
            .Where(s => apiSubsetStrings.Contains(s))
            .ToArray();
    }

    /// <summary>
    /// OIDC RP-Initiated Logout 1.0 §2 — end-session endpoint. Hardened against
    /// every concern <c>C5</c> in the security-hardening tracker raised:
    ///
    /// <list type="bullet">
    ///   <item><description><b>OAUTH-04 / CSRF-01</b> — requires <c>id_token_hint</c>.
    ///   Without it, refuse. The hint serves as the CSRF defence: an attacker
    ///   forcing a victim to hit this endpoint via <c>&lt;img&gt;</c> doesn't
    ///   know the victim's id_token, so can't construct a valid request.</description></item>
    ///   <item><description><b>OAUTH-04 (cont.)</b> — validates that the
    ///   <c>id_token_hint</c>'s <c>sub</c> matches the current cookie session.
    ///   Refuses if a different user is presenting someone else's hint.</description></item>
    ///   <item><description><b>OAUTH-04 (cont.)</b> — validates
    ///   <c>post_logout_redirect_uri</c> with EXACT-match against the
    ///   authoring client's registered URIs (no prefix matching, no wildcards).
    ///   Drops the hard-coded <c>"/"</c> redirect that ignored what the RP
    ///   asked for.</description></item>
    ///   <item><description><b>SESSION-02</b> — revokes every active OAuth
    ///   token + authorization for this (subject, client) pair. Without this,
    ///   a logged-out user's previously issued refresh tokens stayed valid
    ///   until natural expiry, defeating the contractual meaning of "logout".</description></item>
    ///   <item><description><b>OAUTH-18</b> — keeps GET supported (RFC's
    ///   recommended verb for end-session) but the id_token_hint requirement
    ///   makes the GET form non-CSRF-able by construction.</description></item>
    /// </list>
    /// </summary>
    private static async Task<IResult> LogoutAsync(
        HttpContext httpContext,
        SignInManager<ApplicationUser> signInManager,
        IOpenIddictApplicationManager applicationManager,
        IOpenIddictAuthorizationManager authorizationManager,
        IOpenIddictTokenManager tokenManager,
        IClientSessionService clientSessions)
    {
        var request = httpContext.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenID Connect end-session request cannot be retrieved.");

        // OAUTH-04 / CSRF-01 — id_token_hint is mandatory. Without it, anyone
        // can craft a logout link and force the victim's session to die.
        if (string.IsNullOrEmpty(request.IdTokenHint))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "id_token_hint required",
                detail: "The end-session endpoint requires an id_token_hint per " +
                        "OpenID Connect RP-Initiated Logout 1.0. Use /api/account/logout " +
                        "for Modgud application-session logout (with optional upstream " +
                        "OIDC logout; SAML sessions end locally).");
        }

        // OpenIddict already validates the hint's signature (against the realm's
        // signing keys, courtesy of RealmTokenValidationHandler) and emits the
        // claims as a principal under its server scheme — we just authenticate
        // through that scheme to read them.
        var hintAuth = await httpContext.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        var hintSubject = hintAuth.Principal?.GetClaim(Claims.Subject);
        var hintClientId = hintAuth.Principal?.GetClaim(Claims.Audience)
                           ?? hintAuth.Principal?.GetAudiences().FirstOrDefault();

        // Reject anything that didn't end up with a real subject claim. The
        // OpenIddict server scheme is forgiving — it can return a "successful"
        // result with an empty/anonymous principal when the hint is malformed
        // or unverifiable. Treating that as a valid hint would let an attacker
        // pass any garbage string and still trigger the sign-out path.
        if (!hintAuth.Succeeded ||
            hintAuth.Principal?.Identity?.IsAuthenticated != true ||
            string.IsNullOrEmpty(hintSubject))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid id_token_hint",
                detail: "The id_token_hint could not be validated.");
        }

        // Subject-binding: if the user has an active cookie session, it MUST
        // match the hint's subject. Otherwise we'd let an attacker who
        // somehow obtained a victim's id_token sign the victim out remotely
        // even though our cookie says "different user is here".
        var cookieAuth = await httpContext.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        if (cookieAuth.Succeeded && cookieAuth.Principal is not null)
        {
            var cookieSubject = cookieAuth.Principal.FindFirstValue(ClaimTypes.NameIdentifier)
                                ?? cookieAuth.Principal.FindFirstValue(Claims.Subject);
            if (!string.IsNullOrEmpty(cookieSubject) &&
                !string.IsNullOrEmpty(hintSubject) &&
                !string.Equals(cookieSubject, hintSubject, StringComparison.Ordinal))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "id_token_hint does not match the current session",
                    detail: "Cannot end a session that does not belong to the presented id_token_hint.");
            }
        }

        // Resolve the calling RP from the hint's audience. We need it twice:
        // (a) to validate post_logout_redirect_uri against its registered set
        // and (b) to scope token-revocation to that client.
        object? application = null;
        if (!string.IsNullOrEmpty(hintClientId))
        {
            application = await applicationManager.FindByClientIdAsync(hintClientId);
        }

        // OAUTH-04 (cont.) — exact-match validation of post_logout_redirect_uri.
        // RFC 6749 §3.1.2 (re-applied per OIDC RP-Initiated Logout) — no prefix
        // matching, no wildcards, byte-for-byte equality only.
        string? validatedRedirect = null;
        if (!string.IsNullOrEmpty(request.PostLogoutRedirectUri))
        {
            if (application is null)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "post_logout_redirect_uri without resolvable client",
                    detail: "id_token_hint did not name a known client; cannot validate the redirect URI.");
            }

            var registered = await applicationManager.GetPostLogoutRedirectUrisAsync(application);
            if (!registered.Any(u => string.Equals(u, request.PostLogoutRedirectUri, StringComparison.Ordinal)))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "post_logout_redirect_uri not registered",
                    detail: "The supplied post_logout_redirect_uri is not in the client's registered set.");
            }
            validatedRedirect = request.PostLogoutRedirectUri;
        }

        // SESSION-02 — revoke every token + authorization for this
        // (subject, client) pair. Refresh tokens that were issued before the
        // logout become invalid immediately, so a user who logs out gets
        // the contractual guarantee that their previously issued tokens are
        // dead.
        if (!string.IsNullOrEmpty(hintSubject) && application is not null)
        {
            var clientPrimaryKey = await applicationManager.GetIdAsync(application);
            if (!string.IsNullOrEmpty(clientPrimaryKey))
            {
                await foreach (var token in tokenManager.FindAsync(
                    subject: hintSubject, client: clientPrimaryKey, status: null, type: null))
                {
                    await tokenManager.TryRevokeAsync(token);
                }
                var revokedAuthorizations = new List<string>();
                await foreach (var auth in authorizationManager.FindAsync(
                    subject: hintSubject, client: clientPrimaryKey, status: null, type: null, scopes: default))
                {
                    await authorizationManager.TryRevokeAsync(auth);
                    if (await authorizationManager.GetIdAsync(auth) is { Length: > 0 } authorizationId)
                        revokedAuthorizations.Add(authorizationId);
                }

                // EG-06 — the native client sessions built on those authorizations end
                // with them, instead of staying listed until a later refresh fails.
                foreach (var authorizationId in revokedAuthorizations)
                    await clientSessions.EndByRpLogoutAsync(authorizationId, hintClientId!, httpContext.RequestAborted);
            }
        }

        // ADR 0021 — the browser session end names the relying party that asked for
        // it; every other RP of that session gets a logout token, this one does not.
        if (!string.IsNullOrEmpty(hintClientId))
            httpContext.Items[Modgud.Authentication.BackChannelLogout.BackChannelLogoutConstants.InitiatingClientItem] = hintClientId;

        await signInManager.SignOutAsync();

        return Results.SignOut(
            new AuthenticationProperties { RedirectUri = validatedRedirect },
            new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
    }

    internal static async Task<ClaimsPrincipal> CreateClaimsPrincipalAsync(
        ApplicationUser user,
        OpenIddictRequest request,
        IOpenIddictScopeManager scopeManager,
        IEnumerable<string>? scopeOverrides = null,
        UserManager<ApplicationUser>? userManager = null,
        ClaimsPrincipal? cookiePrincipal = null)
    {
        // Identity must use the OpenIddict default authentication type so it processes
        // the claims correctly (Identity's ApplicationScheme identity is filtered out).
        var identity = new ClaimsIdentity(
            authenticationType: TokenValidationParameters.DefaultAuthenticationType,
            nameType: Claims.Name,
            roleType: Claims.Role);

        identity.SetClaim(Claims.Subject, user.Id.ToString());

        // OAUTH-07 — embed the user's current security stamp on the principal.
        // Persisted with the refresh-token (server-side reference token store),
        // NOT emitted into access/id tokens (see GetDestinations — yields
        // nothing for AspNet.Identity.SecurityStamp). On refresh, the stamp
        // is compared to the user's current value; mismatch → invalid_grant.
        if (userManager is not null)
        {
            var stamp = await userManager.GetSecurityStampAsync(user);
            if (!string.IsNullOrEmpty(stamp))
            {
                identity.SetClaim("AspNet.Identity.SecurityStamp", stamp);
            }
        }

        var principal = new ClaimsPrincipal(identity);
        var scopes = scopeOverrides ?? request.GetScopes();
        principal.SetScopes(scopes);

        var resources = await scopeManager.ListResourcesAsync(principal.GetScopes()).ToListAsync();
        if (!string.IsNullOrEmpty(request.ClientId) && !resources.Contains(request.ClientId))
        {
            resources.Add(request.ClientId);
        }
        principal.SetResources(resources);

        if (principal.HasScope(Scopes.Email) && !string.IsNullOrEmpty(user.Email))
        {
            identity.SetClaim(Claims.Email, user.Email);
            identity.SetClaim(Claims.EmailVerified, user.EmailConfirmed.ToString().ToLowerInvariant());
        }

        if (principal.HasScope(Scopes.Profile))
        {
            identity.SetClaim(Claims.PreferredUsername, user.UserName);
            identity.SetClaim(Claims.Name, GetDisplayName(user));

            if (!string.IsNullOrEmpty(user.Firstname)) identity.SetClaim(Claims.GivenName, user.Firstname);
            if (!string.IsNullOrEmpty(user.Lastname)) identity.SetClaim(Claims.FamilyName, user.Lastname);
        }

        // ADR 0026 — a test account is recognisable to every app, whatever the scopes.
        // Read from the user loaded for this grant, so a refresh reflects the marker as
        // it is now.
        if (user.IsTestAccount)
            identity.AddClaim(new Claim(Modgud.Authentication.TestAccounts.TestAccountClaims.Type, "true", ClaimValueTypes.Boolean));

        // Federation v1 (decision D/E): copy the session-group carrier claim(s)
        // from the cookie/grant principal onto this grant. One claim per matched
        // ExternallyDrivable group GUID. GetDestinations yields nothing for this
        // type, so SetDestinations below leaves it with NO destination — it is
        // persisted in the server-side reference token (read back at UserInfo and
        // re-baked at refresh) but never emitted on the wire (hub boundary).
        //   • Authorize path passes the live cookie principal → reflects this
        //     login's freshly-derived groups.
        //   • Refresh/code/device path passes the rehydrated reference-token
        //     principal → re-copies the FROZEN set, no recompute. The session is
        //     the lease (decision E).
        if (cookiePrincipal is not null)
        {
            foreach (var carrier in cookiePrincipal.FindAll(FederationClaimTypes.SessionGroup))
            {
                identity.AddClaim(new Claim(FederationClaimTypes.SessionGroup, carrier.Value));
            }

            // ADR 0021 — sid. From the application cookie (authorize) it is the browser
            // session id; from a code/refresh principal it is whatever that principal
            // already carried, so the value survives every redemption.
            var sid = cookiePrincipal.FindFirstValue(SessionClaimTypes.Sid)
                      ?? cookiePrincipal.FindFirstValue(SessionClaimTypes.BrowserSessionId);
            if (!string.IsNullOrEmpty(sid))
                identity.SetClaim(SessionClaimTypes.Sid, sid);

            // RFC 9449 §5 — carry the DPoP refresh-token binding forward. On the
            // refresh path cookiePrincipal is the rehydrated reference-token
            // principal; re-copying its bound-key thumbprint onto this grant keeps
            // the rotated refresh token sender-constrained, and lets
            // DpopRefreshTokenBindingHandler compare it against the proof presented
            // at this refresh. GetDestinations yields nothing for it (hub-internal,
            // like the session-group carrier). Nothing to copy on the initial
            // authorize/code path — the binding is established at the token exchange.
            var boundJkt = cookiePrincipal.FindFirstValue(
                Modgud.Infrastructure.OpenIddict.Dpop.DpopConstants.RefreshBindingClaimType);
            if (!string.IsNullOrEmpty(boundJkt))
            {
                identity.AddClaim(new Claim(
                    Modgud.Infrastructure.OpenIddict.Dpop.DpopConstants.RefreshBindingClaimType, boundJkt));
            }

            // ADR 0025 — what the sign-in proved. From the cookie (authorize, device
            // verification) or from the code/refresh principal it was minted into, so a
            // token family never claims more than its sign-in reached.
            principal.SetDestinations(GetDestinations);
            ApplySignInClaims(principal, SignInAssurance.ReadFactors(cookiePrincipal));
            return principal;
        }

        principal.SetDestinations(GetDestinations);
        return principal;
    }

    /// <summary>
    /// ADR 0025 — record a sign-in's proven factors on a token principal: the internal
    /// factor carrier (kept in codes and refresh tokens, never on the wire) and the
    /// standard <c>acr</c> / <c>amr</c> for ID and access tokens.
    /// </summary>
    internal static void ApplySignInClaims(ClaimsPrincipal principal, IReadOnlyDictionary<string, DateTimeOffset> factors)
    {
        if (factors.Count == 0 || principal.Identity is not ClaimsIdentity identity) return;
        SignInAssurance.Stamp(identity, factors);
        identity.SetClaim(Claims.AuthenticationContextReference,
            SignInAssurance.ToAcr(SignInAssurance.LevelOf(factors.Keys)));
        identity.SetClaims(Claims.AuthenticationMethodReference,
            SignInAssurance.ToAmr(factors.Keys).ToImmutableArray());
        // dw63 — OIDC Core §2: auth_time, REQUIRED when the RP sent max_age, and what lets an
        // RP verify that prompt=login led to a fresh sign-in. The latest proven factor is when
        // the user last authenticated; the factors ride codes and refresh tokens, so a refresh
        // keeps the original time.
        identity.SetClaim(Claims.AuthenticationTime, factors.Values.Max().ToUnixTimeSeconds());
        principal.SetDestinations(GetDestinations);
    }

    private static string GetDisplayName(ApplicationUser user)
        => AuthorizationEndpointHelpers.GetDisplayName(user);

    /// <summary>
    /// Federation v1.1 — bake the per-audience <c>resource_access</c> block (durable
    /// ∪ session-derived) into the access token at issuance, for BOTH reference and
    /// JWT clients.
    ///
    /// <para>The session-group carrier is a no-destination claim, and OpenIddict's
    /// <c>PrepareAccessTokenPrincipal</c> strips every no-destination claim before
    /// building the access token — including the copy persisted with a reference
    /// token. So the carrier is NOT readable back at UserInfo for reference clients
    /// either (the original v1 "lazy recompute at UserInfo" assumption was wrong).
    /// We therefore compute the union HERE, while the carrier is still on the
    /// issuance principal, and embed only the RESULT — the permissions/roles the RS
    /// is entitled to — as a normal (access-token-destined) claim:</para>
    /// <list type="bullet">
    ///   <item>JWT clients: it rides the self-contained token (RS reads it directly).</item>
    ///   <item>Reference clients: it survives the strip (access-token destination),
    ///   is persisted in the server-side reference payload, stays opaque on the wire,
    ///   and is echoed at UserInfo.</item>
    /// </list>
    /// The carrier itself never gains a destination, so the hub boundary holds: only
    /// the rendered result ever leaves, never the raw group IDs.
    ///
    /// <para>Audiences come from the requested <c>resource=</c> indicators when
    /// present — exactly what <see cref="ResourceIndicatorHandler"/> narrows the
    /// token's <c>aud</c> to — so the baked blocks match the token's audience set and
    /// never over-share. Consistent with decision E (the lease): the set is frozen
    /// for the token's life and re-baked at refresh (durable re-read, session
    /// re-copied frozen). Reference tokens additionally keep instant revocation.</para>
    /// </summary>
    private static async Task BakeFederatedResourceAccessAsync(
        ClaimsPrincipal principal,
        Guid userId,
        OpenIddictRequest request,
        IDocumentSession session,
        IPermissionService permissionService)
    {
        var wantsRoles = principal.HasScope(Scopes.Roles);
        var wantsPermissions = principal.HasScope("permissions");
        if (!wantsRoles && !wantsPermissions) return;

        // The token's aud after ResourceIndicatorHandler == the requested
        // resource= set (validated to be a subset of the granted resources); fall
        // back to the scope-derived set when no indicator was sent. Either way this
        // equals what lands on the token's aud, so the blocks won't over-share.
        var requested = request.GetResources().ToList();
        var audiences = requested.Count > 0 ? requested : principal.GetResources().ToList();

        var resourceAccess = await BuildResourceAccessAsync(
            userId, audiences, wantsRoles, wantsPermissions, session, permissionService,
            ReadSessionGroupIds(principal));
        if (resourceAccess is null) return;

        var identity = (ClaimsIdentity)principal.Identity!;
        identity.SetClaim("resource_access",
            System.Text.Json.JsonSerializer.SerializeToElement(resourceAccess));

        // Re-stamp destinations so the freshly-added claim routes to the access
        // token (GetDestinations default case). SetDestinations only stamps the
        // claims present when it runs, and CreateClaimsPrincipalAsync already ran
        // it before this claim existed.
        principal.SetDestinations(GetDestinations);
    }

    private static IEnumerable<string> GetDestinations(Claim claim)
        => AuthorizationEndpointHelpers.GetDestinations(claim);

    /// <summary>
    /// Federation v1 (decision D) — reads the internal <c>modgud:session-group</c>
    /// carrier off a principal and parses each value to a group GUID. One claim
    /// per group; malformed values are skipped defensively. Returns an empty set
    /// when none are present (password / JWT-access / non-federated logins).
    /// </summary>
    private static IReadOnlyCollection<Guid> ReadSessionGroupIds(ClaimsPrincipal principal)
    {
        List<Guid>? ids = null;
        foreach (var claim in principal.FindAll(FederationClaimTypes.SessionGroup))
        {
            if (Guid.TryParse(claim.Value, out var id))
                (ids ??= []).Add(id);
        }
        return ids is null ? Array.Empty<Guid>() : ids;
    }

    /// <summary>
    /// OAUTH-14 — read the <c>cocoar:enabled</c> property off the OAuth
    /// application. Missing → treated as enabled (matches the legacy
    /// default-true semantics from before the property was introduced); a value
    /// that is not a JSON boolean counts as disabled (EG-04, fail closed).
    /// </summary>
    private static async Task<bool> IsApplicationEnabledAsync(
        IOpenIddictApplicationManager applicationManager,
        object application)
        => Modgud.Infrastructure.OpenIddict.OAuthClientEnabled.IsEnabled(
            await applicationManager.GetPropertiesAsync(application));

    /// <summary>
    /// OAUTH-14 — refuse the request if any requested scope is marked
    /// <c>Enabled=false</c> in the per-tenant <see cref="OAuthScopeState"/>
    /// document. Standard OIDC scopes (openid/email/profile/...) are
    /// seeded with Enabled=true and never get flipped, so this only
    /// rejects when an admin explicitly disabled a custom scope.
    /// </summary>
    private static async Task<IResult?> ValidateScopesEnabledAsync(
        IEnumerable<string> requestedScopes,
        IDocumentSession session)
    {
        var requested = requestedScopes.Where(s => !string.IsNullOrEmpty(s)).ToHashSet(StringComparer.Ordinal);
        if (requested.Count == 0) return null;

        var disabled = await session.Query<OAuthScopeState>()
            .Where(s => !s.IsDeleted && !s.Enabled && requested.Contains(s.Name))
            .Select(s => s.Name)
            .ToListAsync();

        if (disabled.Count == 0) return null;

        return Results.Forbid(
            new AuthenticationProperties(new Dictionary<string, string?>
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidScope,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                    $"The following scope(s) are disabled: {string.Join(", ", disabled)}.",
            }),
            new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
    }

    /// <summary>
    /// Stufe-3 scope restriction. Returns <c>null</c> if every requested scope
    /// is allowed for the calling client; otherwise returns a forbid result
    /// carrying <c>invalid_scope</c>.
    ///
    /// <para>Rules:</para>
    /// <list type="bullet">
    ///   <item>Scope not registered in our DB → ignored here (let OpenIddict
    ///         decide; e.g. built-in <c>openid</c> on a fresh tenant).</item>
    ///   <item>Scope registered with <c>AppId == null</c> → always allowed
    ///         (standard OIDC scopes, cross-app utility scopes).</item>
    ///   <item>Scope registered with a non-null <c>AppId</c> → only allowed
    ///         when the calling client's <c>AppId</c> matches.</item>
    ///   <item>Dynamic client (DCR / CIMD) → every registered scope must pass
    ///         <see cref="DynamicClientScopePolicy"/> instead: the per-scope
    ///         opt-in, or an open standard scope.</item>
    /// </list>
    /// </summary>
    private static async Task<IResult?> ValidateScopeRestrictionAsync(
        string? clientId, IEnumerable<string> requestedScopes, IDocumentSession session,
        CimdClientResolver cimdResolver, CancellationToken cancellationToken)
    {
        var scopeNames = requestedScopes?.ToArray() ?? Array.Empty<string>();
        if (scopeNames.Length == 0) return null;

        // Load scope projections by name once — far fewer DB hits than per-scope.
        var scopes = await session.Query<OAuthScopeState>()
            .Where(s => scopeNames.Contains(s.Name) && !s.IsDeleted)
            .ToListAsync(cancellationToken);

        // Nothing to restrict when every requested scope is one any client may
        // hold — an open standard scope — so the common `openid profile email`
        // request never pays for a client lookup. App-scoped and custom global
        // scopes need the client to decide.
        var appScoped = scopes.Where(s => s.AppId.HasValue).ToList();
        if (scopes.All(s => DynamicClientScopePolicy.IsOpenStandardScope(s.Name))) return null;

        // Resolve the calling client. We need it twice: once for the
        // app-link set, once for the IsDynamicallyRegistered flag.
        OAuthApplicationState? client = null;
        if (!string.IsNullOrEmpty(clientId))
        {
            client = await session.Query<OAuthApplicationState>()
                .FirstOrDefaultAsync(c => c.ClientId == clientId && !c.IsDeleted, cancellationToken);

            // CIMD clients are non-persisted; resolve the synthesized client so
            // the dynamic-registration scope-opt-in path below applies to them
            // (the synthetic client carries DcrIsDynamicallyRegistered=true).
            client ??= await cimdResolver.ResolveAsync(clientId, cancellationToken);
        }

        // DCR clients have no AppIds by design — they're realm-wide
        // public PKCE clients minted via /connect/register. The
        // triple-opt-in design uses per-scope `AllowDynamicRegistrationClients`
        // as the boundary instead of the app-link check: an app-scoped
        // scope is reachable by a DCR client iff the realm-admin opted
        // it in via that flag. The audience-containment handler
        // additionally requires `resource=` to point at an opted-in
        // OAuthApi, so the security primitive holds without needing
        // the client to share an App with the scope.
        var isDcrClient = client is not null
            && ReadDcrFlag(client.Properties, OAuthApplicationPropertyKeys.DcrIsDynamicallyRegistered);

        if (isDcrClient)
        {
            // Same verdict as DynamicClientScopeHandler in the OpenIddict pipeline;
            // this copy also covers the consent continuation, where that pipeline
            // does not run. Global custom scopes need the opt-in as much as
            // app-scoped ones — the flag is the boundary, not the App link.
            var refused = scopes.FirstOrDefault(s => !DynamicClientScopePolicy.IsRequestable(s));
            if (refused is not null)
            {
                return Results.Forbid(
                    new AuthenticationProperties(new Dictionary<string, string?>
                    {
                        [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidScope,
                        [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                            DynamicClientScopeHandler.DescribeRefusal(refused),
                    }),
                    new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
            }
            return null;
        }

        // Non-DCR client: app-scoped scope must intersect the client's
        // own App set. (Global scopes — AppId == null — are not restricted
        // for registered clients.)
        if (appScoped.Count == 0) return null;
        var clientAppIds = client?.AppIds.ToHashSet() ?? new HashSet<Guid>();
        var bad = appScoped.FirstOrDefault(s => !clientAppIds.Contains(s.AppId!.Value));
        if (bad is not null)
        {
            var description = clientAppIds.Count == 0
                ? $"Scope '{bad.Name}' is restricted to a specific app, but the calling client is not linked to any."
                : $"Scope '{bad.Name}' is not in the calling client's app set.";
            return Results.Forbid(
                new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidScope,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
                }),
                new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
        }

        return null;
    }

    /// <summary>
    /// ADR-0011 first-signal-consistency invariant. When the request arrived on
    /// an Application subdomain (the Host pinned an App — Phase 1), the presented
    /// client must belong to that Application OR be realm-wide (empty
    /// <c>AppIds</c>). A client bound to a <em>different</em> App is a cross-app
    /// confusion / confused-deputy surface and is rejected. No Host pin = the
    /// <c>client_id</c> is the first signal and there is nothing to reconcile.
    /// </summary>
    private static async Task<IResult?> ValidateFirstSignalConsistencyAsync(
        HttpContext httpContext, string? clientId, IDocumentSession session,
        CimdClientResolver cimdResolver, CancellationToken cancellationToken)
    {
        if (httpContext.GetApplicationId() is not { } pinnedApplicationId) return null;
        if (string.IsNullOrEmpty(clientId)) return null;

        var client = await session.Query<OAuthApplicationState>()
            .FirstOrDefaultAsync(c => c.ClientId == clientId && !c.IsDeleted, cancellationToken);
        // CIMD clients are non-persisted + realm-wide (no AppIds) — resolve so the
        // realm-wide allowance below applies rather than treating them as unknown.
        client ??= await cimdResolver.ResolveAsync(clientId, cancellationToken);

        // Unknown client: not our concern — the standard client validation rejects it.
        if (client is null) return null;

        if (!AuthorizationEndpointHelpers.IsCrossAppViolation(pinnedApplicationId, client.AppIds))
            return null;

        return Results.Forbid(
            new AuthenticationProperties(new Dictionary<string, string?>
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidRequest,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                    "The client is not associated with the application for this origin.",
            }),
            new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
    }

    /// <summary>Reads a cocoar:* boolean from a Marten-serialised
    /// Properties dict. The value may come back as a plain bool
    /// (Newtonsoft default) OR a JsonElement depending on the
    /// serializer the host happens to use — both cases handled.</summary>
    private static bool ReadDcrFlag(IDictionary<string, object?> props, string key)
    {
        if (!props.TryGetValue(key, out var raw) || raw is null) return false;
        return raw switch
        {
            bool b => b,
            System.Text.Json.JsonElement el when el.ValueKind is System.Text.Json.JsonValueKind.True => true,
            _ => false,
        };
    }

    /// <summary>
    /// GS-CO-01 — the consumer notification for a staffing session that a new tap on the
    /// same terminal replaced. It names the REPLACED session's own position: on a
    /// multi-position terminal the new tap may staff a different one (A → B), and a
    /// consumer correlating per position must see A's shift end, not B's.
    /// </summary>
    internal static PositionStaffingSessionEnded SupersededSessionEnded(
        StaffingSession superseded, DateTimeOffset endedAt) =>
        new(superseded.PositionPrincipalId, superseded.TerminalEnrollmentId, superseded.Id,
            StaffingSessionEndReason.ReplacedByNewActivation, endedAt);
}

/// <summary>
/// Pure helpers extracted from <see cref="AuthorizationEndpoints"/> so the
/// id-token claim destinations (which scopes leak which claim into the
/// id_token) and the userinfo display-name fallback can be unit-tested
/// without a host. Both are subtle correctness contracts toward OpenIddict
/// — drift here changes what gets baked into tokens.
/// <para>Internal — only the endpoint and its tests should depend on it.</para>
/// </summary>
internal static class AuthorizationEndpointHelpers
{
    /// <summary>
    /// Returns "Firstname Lastname" if either is present (trimmed for the
    /// firstname-only / lastname-only edge cases), else the username.
    /// Used both in the userinfo response and as the <c>name</c> claim source
    /// when the <c>profile</c> scope is granted.
    /// </summary>
    public static string GetDisplayName(ApplicationUser user)
    {
        if (!string.IsNullOrEmpty(user.Firstname) || !string.IsNullOrEmpty(user.Lastname))
        {
            return $"{user.Firstname} {user.Lastname}".Trim();
        }
        return user.UserName;
    }

    /// <summary>
    /// ADR-0011 first-signal-consistency decision (pure). Given the App pinned by
    /// the request Host (Phase 1) and the presented client's App set, returns
    /// <c>true</c> iff this is a cross-app violation that must be rejected:
    /// <list type="bullet">
    ///   <item>no Host-pinned App → no violation (client_id leads);</item>
    ///   <item>client has empty <c>AppIds</c> (realm-wide) → no violation;</item>
    ///   <item>client's <c>AppIds</c> contains the pinned App → consistent;</item>
    ///   <item>client is bound only to other App(s) → <b>violation</b>.</item>
    /// </list>
    /// </summary>
    public static bool IsCrossAppViolation(Guid? hostPinnedApplicationId, IReadOnlyCollection<Guid> clientAppIds)
    {
        if (hostPinnedApplicationId is not { } applicationId) return false;
        if (clientAppIds.Count == 0) return false;
        return !clientAppIds.Contains(applicationId);
    }

    /// <summary>
    /// Maps each claim type to the token(s) it may be embedded in. The
    /// per-scope guard ensures we never put profile data in the id_token
    /// unless the relying party actually asked for the matching scope.
    /// <c>SecurityStamp</c> is intentionally yielded into NEITHER token — it's
    /// internal to ASP.NET Identity and would be a leak.
    /// <para>
    /// All standard OIDC claims that the principal-builder actually sets
    /// (<see cref="AuthorizationEndpoints.CreateClaimsPrincipalAsync"/>) must
    /// have an explicit case here — otherwise they fall through to the
    /// access-token-only default and never reach the id_token. The default is
    /// the conservative choice for unknown custom app claims.
    /// </para>
    /// </summary>
    public static IEnumerable<string> GetDestinations(Claim claim)
    {
        switch (claim.Type)
        {
            // OIDC `profile` scope claims
            case Claims.Name or Claims.PreferredUsername or Claims.GivenName or Claims.FamilyName:
                yield return Destinations.AccessToken;
                if (claim.Subject?.HasScope(Scopes.Profile) == true) yield return Destinations.IdentityToken;
                yield break;

            // OIDC `email` scope claims
            case Claims.Email or Claims.EmailVerified:
                yield return Destinations.AccessToken;
                if (claim.Subject?.HasScope(Scopes.Email) == true) yield return Destinations.IdentityToken;
                yield break;

            // OIDC `roles` scope claim
            case Claims.Role:
                yield return Destinations.AccessToken;
                if (claim.Subject?.HasScope(Scopes.Roles) == true) yield return Destinations.IdentityToken;
                yield break;

            case "AspNet.Identity.SecurityStamp":
            case SessionClaimTypes.ClientSessionId:
                yield break;

            // ADR 0021 — the session identifier reaches the ID token (OIDC sid) and the
            // access token (so a resource server can drop tokens of an ended session);
            // introspection echoes access-token claims.
            case SessionClaimTypes.Sid:
                yield return Destinations.AccessToken;
                yield return Destinations.IdentityToken;
                yield break;

            // Federation v1 (hub boundary, decision D): the session-group carrier
            // is INTERNAL — it rides the server-side reference token and is unioned
            // into resource_access at UserInfo/token time, but must NEVER reach the
            // wire. Yield nothing for either token (exactly like SecurityStamp).
            case FederationClaimTypes.SessionGroup:
                yield break;

            // RFC 9449 §5 — the DPoP refresh-token binding carrier. Internal: it is
            // persisted in the server-side refresh token so the binding survives
            // rotation, but must never reach an access/id token (a resource server
            // reads the binding from cnf.jkt). Yield nothing (like SecurityStamp).
            case Modgud.Infrastructure.OpenIddict.Dpop.DpopConstants.RefreshBindingClaimType:
                yield break;

            // ADR 0025 — the factor carrier is internal (it rides codes and refresh
            // tokens so the level survives redemption); acr/amr are the public form.
            case SignInAssurance.FactorClaimType:
                yield break;
            case Claims.AuthenticationContextReference or Claims.AuthenticationMethodReference
                or Claims.AuthenticationTime:
                yield return Destinations.AccessToken;
                yield return Destinations.IdentityToken;
                yield break;

            // ADR 0026 — every token of a test account says so.
            case Modgud.Authentication.TestAccounts.TestAccountClaims.Type:
                yield return Destinations.AccessToken;
                yield return Destinations.IdentityToken;
                yield break;

            default:
                yield return Destinations.AccessToken;
                yield break;
        }
    }
}
