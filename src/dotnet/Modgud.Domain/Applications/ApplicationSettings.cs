using Modgud.Domain.Realms;

namespace Modgud.Domain.Applications;

/// <summary>
/// Per-Application configuration overrides (ADR-0011). A tenant-scoped
/// document keyed by <see cref="Modgud.Authorization.Apps.App.Id"/> — one row
/// per Application that has any override. Sparse: every section is nullable,
/// and within a section every field is nullable, so "never configured" reads
/// as "inherit the realm default" with no separate exists-yet branch. The
/// effective config is computed by <see cref="EffectiveSettings.Merge"/>
/// (App overrides merged field-by-field over <see cref="RealmSettings"/>).
///
/// <para>Why a separate doc rather than extending the event-sourced
/// <see cref="Modgud.Authorization.Apps.App"/> aggregate (ADR-0011 D1): the
/// <c>App</c> aggregate is a permission catalog — folding config-mutation
/// events into it conflates two concerns. This doc instead mirrors the
/// existing <see cref="RealmSettings"/> singleton shape, so the cascade is a
/// trivial field-merge and the admin write path parallels
/// <c>RealmSettingsService</c>. Lazy-created on first write; absence = the
/// Application overrides nothing, so an existing realm with no Application
/// docs behaves exactly as today (zero migration).</para>
/// </summary>
public class ApplicationSettings
{
    /// <summary>F7-05 — the stored document's version (Marten optimistic concurrency).</summary>
    public Guid Version { get; set; }

    /// <summary>The owning <see cref="Modgud.Authorization.Apps.App.Id"/>.
    /// One <c>ApplicationSettings</c> doc per App.</summary>
    public Guid Id { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>The Application's own origin (subdomain). Null = no own
    /// origin; the Application is reached via the tenant URL and inherits its
    /// outer shell. Consumed from Phase 1 (Host → Application resolution).</summary>
    public ApplicationOrigin? Origin { get; set; }

    /// <summary>Per-Application SPA branding overrides, merged field-by-field
    /// over the realm <see cref="BrandingSettings"/>. Reuses the realm record
    /// because every branding field is already nullable. Null = inherit the
    /// realm branding wholesale.</summary>
    public BrandingSettings? Branding { get; set; }

    /// <summary>Safe Cocoar token overrides scoped by the SPA to custom
    /// PageBuilder pages for this Application. Unlike Branding this has no
    /// realm fallback and must never affect built-in auth views or Modgud UI.</summary>
    public ApplicationPageTheme? PageTheme { get; set; }

    /// <summary>Per-Application email branding. Null = inherit the realm /
    /// deployment email branding. Consumed in Phase 6.</summary>
    public ApplicationEmailBranding? EmailBranding { get; set; }

    /// <summary>Controls the fixed login experience for this Application.
    /// A null section inherits the realm-wide behaviour (all enabled methods).
    /// A non-null provider list is ordered and acts as an allow-list.</summary>
    public ApplicationLoginExperience? LoginExperience { get; set; }

    /// <summary>ADR 0027 — who may enter this Application. Null = everyone who can sign in
    /// to the realm.</summary>
    public ApplicationAccess? Access { get; set; }

    /// <summary>Per-Application self-registration facet: the
    /// <see cref="SelfRegPosture"/> plus per-field overrides of the realm
    /// <see cref="SelfRegistrationSettings"/> policy (captcha stays realm-level).
    /// Null section = inherit; a null <see cref="ApplicationSelfRegistration.Posture"/>
    /// within a present section resolves to the Application default
    /// (<see cref="Applications.SelfRegPosture.JitOnOtp"/>).</summary>
    public ApplicationSelfRegistration? SelfRegistration { get; set; }

    /// <summary>Per-Application native (cookieless) grant overrides, merged
    /// field-by-field over the realm <see cref="NativeGrantSettings"/>. Null =
    /// inherit the realm native-grant settings.</summary>
    public ApplicationNativeGrantOverrides? NativeGrants { get; set; }

    /// <summary>ADR 0025 — per-Application overrides of the realm
    /// <see cref="SignInPolicy"/>, merged field-by-field. Null = inherit.</summary>
    public ApplicationSignInOverrides? SignIn { get; set; }

    /// <summary>ADR 0019 — sparse per-App overrides of the realm's auth rate limits:
    /// only the dimensions set here win, the allowlist/mode replace the realm's when
    /// set. Null = inherit everything.</summary>
    public Modgud.Domain.Realms.AuthRateLimitSettings? AuthRateLimits { get; set; }

    /// <summary>Per-Application defaults for native OAuth client/device
    /// sessions. A concrete OAuth client may override these values.</summary>
    public ApplicationClientSessionOverrides? ClientSessions { get; set; }

    /// <summary>Per-Application Dynamic Client Registration overrides, merged
    /// field-by-field over the realm <see cref="DcrSettings"/>. Null = inherit.</summary>
    public ApplicationDcrOverrides? Dcr { get; set; }

    /// <summary>Per-Application Client ID Metadata Document (CIMD) overrides,
    /// merged field-by-field over the realm <see cref="CimdSettings"/>. Null =
    /// inherit.</summary>
    public ApplicationCimdOverrides? Cimd { get; set; }

    /// <summary>Per-Application registration-field requirement overrides, merged
    /// field-by-field over the realm <see cref="RegistrationFieldsSettings"/>.
    /// Null = inherit the realm policy. Lets a Consumer App stay email-only
    /// while an Enterprise App in the same tenant requires given/family name.</summary>
    public ApplicationRegistrationFieldsOverrides? RegistrationFields { get; set; }

    /// <summary>
    /// Consumer-facing, resumable Application change feed. This is an explicit
    /// per-App opt-in: <c>null</c> and <see cref="ApplicationChangeFeedSettings.Enabled"/>
    /// <c>false</c> both mean that no remote consumer may subscribe. Retention
    /// keeps the union of the age window and the newest event count, so a quiet
    /// App never loses its last known resume window merely because time passed.
    /// </summary>
    public ApplicationChangeFeedSettings? ChangeFeed { get; set; }

    /// <summary>LEGACY (pre-ADR-0013): single per-Application PageBuilder
    /// schema per slot. Retained only for <see cref="MigratePagesToSlots"/> to
    /// convert on load; cleared on the next save. New reads/writes use
    /// <see cref="PageSlots"/>.</summary>
    public Dictionary<string, string>? Pages { get; set; }

    /// <summary>Per-Application PageBuilder selection keyed by SPA page slot
    /// (ADR-0013). An App does not own variants — the library is realm-global;
    /// each entry only records whether the App inherits the realm selection or
    /// overrides it (built-in / a realm variant id). Managed through the
    /// dedicated Application page endpoints so an ordinary App settings update
    /// cannot erase the selection.</summary>
    public Dictionary<string, AppPageSlot>? PageSlots { get; set; }

    /// <summary>Lazily drop the legacy single-schema <see cref="Pages"/>
    /// dictionary (ADR-0013). Applications no longer author their own page
    /// schemas — the variant library is realm-global — so a legacy App override
    /// cannot be represented; the slot falls back to inheriting the realm.
    /// Returns <c>true</c> when it changed the document.</summary>
    public bool MigratePagesToSlots()
    {
        if (Pages is not null) { Pages = null; return true; }
        return false;
    }
}

/// <summary>An Application's own origin. Phase-1 resolution maps a host to an
/// App via the global <c>Realm.ApplicationDomains</c> map; this record holds
/// the canonical subdomain for the Application's outer shell.</summary>
public record ApplicationOrigin
{
    /// <summary>The Application's fully-qualified subdomain host (e.g.
    /// <c>acmelist.cocoar.app</c>). Null = no own origin.</summary>
    public string? Subdomain { get; init; }
}

public record ApplicationPageTheme
{
    public string? AccentColor { get; init; }
    public string? ErrorColor { get; init; }
    public int? ButtonRadiusPx { get; init; }
    public int? InputRadiusPx { get; init; }
    public int? CardRadiusPx { get; init; }
    public string? BodyFontFamily { get; init; }
    public string? TitleFontFamily { get; init; }
}

/// <summary>Per-Application email branding overrides. The deployment-level
/// "from" address stays global (<c>EmailConfiguration</c>); only the
/// in-template product name / display varies per Application. All fields
/// nullable for field-by-field inheritance.</summary>
public record ApplicationEmailBranding
{
    /// <summary>Product name used in email subjects / bodies. Null = inherit
    /// the realm branding product name (or the "Modgud" default).</summary>
    public string? ProductName { get; init; }
    public string? SubjectPrefix { get; init; }
    public string? Preheader { get; init; }
    public string? FooterText { get; init; }
    public string? FromName { get; init; }
    /// <summary>Sender address override. Null = inherit the realm's, then the
    /// deployment's. Deliverability is the configuring admin's responsibility.</summary>
    public string? FromAddress { get; init; }
    public string? ReplyTo { get; init; }
}

public record ApplicationLoginExperience
{
    public bool? InternalLoginEnabled { get; init; }
    public bool? MagicLinkEnabled { get; init; }
    public List<Guid>? LoginProviderIds { get; init; }
}

/// <summary>ADR 0027 — entry to an Application, decided by Modgud before it issues a token.</summary>
public record ApplicationAccess
{
    /// <summary>Only users in a group whose <c>BoundTo</c> names this Application get tokens
    /// for it, directly or through nested groups. The <c>*</c> binding does not count.</summary>
    public bool RequireAssignment { get; init; }
}

/// <summary>Per-Application self-registration overrides: the posture plus
/// nullable mirrors of the realm <see cref="SelfRegistrationSettings"/> policy
/// fields. Captcha (site key / secret) is deliberately NOT overridable per-App —
/// it stays a realm/deployment concern. A null field inherits the realm value.</summary>
public record ApplicationSelfRegistration
{
    /// <summary>Registration posture. Null = inherit the Application default
    /// (<see cref="Applications.SelfRegPosture.JitOnOtp"/>).</summary>
    public SelfRegPosture? Posture { get; init; }

    public bool? Enabled { get; init; }
    public bool? RequireEmailVerification { get; init; }
    public string[]? AllowedEmailDomains { get; init; }
    public bool? RequireAdminApproval { get; init; }
    public string[]? DefaultGroupIds { get; init; }
    public string? TermsOfServiceUrl { get; init; }
    public string? PrivacyPolicyUrl { get; init; }
}

/// <summary>Nullable-field mirror of <see cref="NativeGrantSettings"/> so each
/// field can be individually overridden or inherited. A null field inherits
/// the realm value.</summary>
public record ApplicationNativeGrantOverrides
{
    public bool? Enabled { get; init; }
    public TimeSpan? AccessTokenLifetime { get; init; }
    public bool? RequireRecentSignInForPasskeyChanges { get; init; }
}

/// <summary>Nullable-field mirror of <see cref="SignInPolicy"/> (ADR 0025), plus the
/// App's WebAuthn RP ID. A null field inherits the realm value.</summary>
public record ApplicationSignInOverrides
{
    public SignInLevel? MinimumLevel { get; init; }
    public int? SetupGraceDays { get; init; }
    public bool? Password { get; init; }
    public bool? EmailCode { get; init; }
    public bool? Passkey { get; init; }
    public bool? Totp { get; init; }
    public bool? EmailAfterPassword { get; init; }
    public OwnFactorNotOffered? OwnFactorNotOffered { get; init; }

    /// <summary>The WebAuthn RP ID passkeys of this App are bound to. Null = the realm's
    /// primary domain. A client may still override it with its own RP ID. The login page
    /// uses it when the sign-in's target is this App.</summary>
    public string? PasskeyRpId { get; init; }

    /// <summary>WebAuthn related origin requests: the App publishes
    /// <c>https://{PasskeyRpId}/.well-known/webauthn</c> listing Modgud's login origin(s), so
    /// browsers that support related origins offer the App's passkeys on the Modgud login
    /// page even though it is not served under the App's RP ID. Only meaningful with
    /// <see cref="PasskeyRpId"/>. Null/false = only a login page served on the App's own
    /// domain uses the App's RP ID.</summary>
    public bool? PasskeyRelatedOrigins { get; init; }

    /// <summary>Origins of this App's native apps whose platform reports no web origin, so
    /// they may use its passkeys: an Android app as
    /// <c>android:apk-key-hash:&lt;base64url SHA-256 of the signing certificate&gt;</c>, any
    /// other app with the exact origin it signs (e.g. <c>app://notes</c>). Web origins are
    /// never listed here. Accepted only for a ceremony on <see cref="PasskeyRpId"/> whose
    /// client belongs to this App, and only as an exact match. The app side of the trust is
    /// the platform's association with the RP (Android:
    /// <c>https://{PasskeyRpId}/.well-known/assetlinks.json</c>). Null = none.</summary>
    public string[]? PasskeyAppOrigins { get; init; }
}

/// <summary>Nullable-field mirror of <see cref="ClientSessionPolicy"/>. Null
/// fields inherit the realm policy.</summary>
public record ApplicationClientSessionOverrides
{
    public TimeSpan? IdleLifetime { get; init; }
    public TimeSpan? AbsoluteLifetime { get; init; }
}

/// <summary>Nullable-field mirror of <see cref="DcrSettings"/>. A null field
/// inherits the realm value. (GcTtlDays is read by the realm-iterating GC job,
/// not the per-request registration endpoint, so it stays effectively realm-level
/// even if set here.)</summary>
public record ApplicationDcrOverrides
{
    public bool? Enabled { get; init; }
    public TimeSpan? AccessTokenLifetime { get; init; }
    public TimeSpan? RefreshTokenLifetime { get; init; }
    public int? GcTtlDays { get; init; }
    public int? PerIpRateLimitPerHour { get; init; }
    public int? PerRealmRateLimitPerDay { get; init; }
    public string[]? ReservedNames { get; init; }
}

/// <summary>Nullable-field mirror of <see cref="CimdSettings"/>. A null field
/// inherits the realm value.</summary>
public record ApplicationCimdOverrides
{
    public bool? Enabled { get; init; }
    public TimeSpan? AccessTokenLifetime { get; init; }
    public TimeSpan? RefreshTokenLifetime { get; init; }
}

/// <summary>Nullable-field mirror of <see cref="RegistrationFieldsSettings"/>.
/// A null field inherits the realm requirement for that field.</summary>
public record ApplicationRegistrationFieldsOverrides
{
    public FieldRequirement? Username { get; init; }
    public FieldRequirement? Firstname { get; init; }
    public FieldRequirement? Lastname { get; init; }
}

/// <summary>
/// Per-Application retention and enablement policy for the resumable change
/// feed. Defaults are deliberately conservative and may be tuned per App.
/// </summary>
public sealed record ApplicationChangeFeedSettings
{
    public bool Enabled { get; init; }
    public TimeSpan MinimumRetentionAge { get; init; } = TimeSpan.FromDays(7);
    public int MinimumEventCount { get; init; } = 1_000;

    public static ApplicationChangeFeedSettings Disabled { get; } = new();
}
