# Realm Settings

**Realm Settings** are realm-wide configuration owned by the **realm admin** (not the Control-Plane admin). They live in the tenant database as a singleton document and are managed via Administration → **Realm Settings**.

::: info Realm structure vs. Realm settings
- **[Realms](./realms)** (structural metadata: slug, domains, Control-Plane flag, active state) are managed by the **Control-Plane admin** only.
- **Realm Settings** (self-registration, DCR policy, branding, …) are managed by the **realm admin** inside their own realm. The Control-Plane admin reaches their own realm's settings the same way as any other realm admin would — through this page.
:::

::: tip These are the realm defaults — Applications can override them
The Self-Registration, Registration-Fields, Client Sessions, DCR, CIMD and Native Passwordless
Grants policies (and branding / email branding) set here are the **realm
defaults**. An individual [Application](./applications#application-settings)
can override a slice of them per-app (sparse, field by field — anything it
doesn't set inherits the realm value here). Captcha, account deletion and the
DCR garbage-collection interval stay realm-only.
:::

## Tabs

The page currently has these tabs:

- [Self-Registration](#self-registration) — public sign-up policy
- [Registration Fields](#registration-fields) — which identity fields are
  required when an account is created
- [Security (sign-in)](#security-sign-in) — the realm's sign-in policy: levels, methods, setup grace
- [Sessions](#sessions) — browser/SSO policy and the native/OAuth client-session default
- [Dynamic Client Registration](#dynamic-client-registration) —
  anonymous OAuth-client registration policy (linked detail page:
  [Dynamic Client Registration](./dynamic-client-registration))
- **Client ID Metadata Documents** — fetch-on-demand OAuth-client
  identification by HTTPS-URL `client_id` (linked detail page:
  [Client ID Metadata Documents](./client-id-metadata-documents)).
  Off by default.
- **Native Passwordless Grants** — the per-realm master toggle for the
  cookieless `urn:cocoar:*` grants, the access-token lifetime, and *Passkey changes require a
  recent sign-in* (off by default; see [Native app integration](../integrate/native-apps#manage-passkeys-list-revoke))
- [Rate Limits](#rate-limits) — request ceilings per source, target, client, app and device for the realm's auth endpoints
- [Account Deletion](#account-deletion) — grace period and recycle-bin retention policy
- [Signing Keys](#signing-keys) — rotate the realm's OAuth/OIDC token-signing key

Per-realm **branding** is configured on a separate page under
Platform — see [Customization → Branding](../platform/branding).

Permissions: `realm-settings:read` / `realm-settings:write`. The
realm-admin role grants both via the `realm:admin` bypass.

**Two admins at once.** The realm settings are one record. When another
admin saved them after you opened the page, your save is refused with
"changed by someone else" instead of overwriting their change: reload
the page and apply your change again. Over the API, `GET` returns the
record's `Version` and a `PATCH` sends it back as `ExpectedVersion`; a
different stored version answers `409 RealmSettings.Changed`. A `PATCH`
without `ExpectedVersion` is not checked. The same holds for an app's
settings (`ExpectedSettingsVersion` on `PUT /api/app/{id}`, `409
App.SettingsChanged`).

## Self-Registration

Public sign-up: visitors can create an account themselves at `/register`. Opt-in per realm, **disabled by default** — anonymous probes to `/api/account/self-registration-info` return the all-defaults shape so disabled realms can't be enumerated.

### Enabling self-registration

1. Open Administration → **Realm Settings** → tab **Self-Registration**.
2. Check **Enable self-registration**.
3. Configure the additional fields that appear (see below).
4. **Save**.

Once enabled, the login page picks up a **"No account yet? Register →"** link and `/register` becomes reachable.

::: tip Registration before proof
Submitting the form does **not** create a user. Modgud keeps a *pending registration* for the address — hashed password, names, the snapshotted default groups and approval flag — and creates the account only when the verification link is clicked. One pending record per address, overwritten by the latest request, hard-deleted on verification or after 24 hours. A stranger can therefore never block someone's address, and an abandoned sign-up leaves nothing behind.
:::

### Fields

| Field | Default | Meaning |
| --- | --- | --- |
| **Enable self-registration** | off | Master toggle. When off, the `/register` route returns the same anti-enumeration response as a never-registered email. |
| **Require email verification** | on | The sign-up is held as a pending registration (24 h) and the account is created only when the verification link is clicked. Turn off only for trusted-internal scenarios — then the account is created immediately, confirmed. |
| **Require admin approval** | off | Layered on top of email verification — after the user confirms the link, the account stays `IsActive=false` until an admin flips the flag manually. Useful for moderated communities. |
| **Allowed email domains** | empty (all) | Whitelist. Empty = accept any domain. Case-insensitive match on the part after the last `@`. |
| **Default groups** | empty | Groups the new user is auto-attached to once the account is fully active (post-verification + post-approval). Role memberships flow through groups, so this is the lever for "what can self-registered users do?". |
| **Terms-of-Service URL** | empty | When set: the registration form shows a required "I accept" checkbox linking here. The endpoint rejects submissions without the checkbox ticked. |
| **Privacy Policy URL** | empty | When set: rendered as a discreet footer link on the registration form. No checkbox. |
| **Enable Cloudflare Turnstile captcha** | off | Independent of the master toggle. See [Captcha](#captcha) below. |
| **Captcha site key** | empty | Per-realm Turnstile site key. Empty + captcha enabled = falls back to the Cocoar-default keys. |
| **Captcha secret** | not set | Per-realm Turnstile secret, encrypted at rest. Write-only — never returned, only an "is configured" flag. Empty + save = clear (revert to Cocoar default). |

### Captcha

Cloudflare Turnstile is the only supported captcha provider. It is **independent of the master toggle** so two scenarios both work:

- **Public-internet deployment** → enable captcha, configure either per-realm keys or rely on the Cocoar-default keys configured via the `Turnstile__SiteKey` / `Turnstile__SecretKey` environment variables.
- **Air-gapped / intern deployment** → leave captcha disabled. Modgud then never calls out to `challenges.cloudflare.com`. Honeypot field + per-email rate-limit (1/min, 3/hour) cover the bot-spam surface.

Resolution order when the captcha is enabled:

1. Per-realm site key + per-realm secret if both set
2. Cocoar-default site key + Cocoar-default secret
3. None configured → the verifier rejects every registration and logs a `WARN` so the admin notices the misconfiguration

::: tip One captcha secret per realm
The captcha secret is encrypted with ASP.NET Data Protection (purpose `Modgud.SelfRegistration.CaptchaSecret.v1`). Migrating data-protection keys between deployments invalidates all per-realm captcha secrets — they need to be re-entered. The same warning applies to login-provider client secrets.
:::

### Anti-enumeration

The public endpoints are explicitly engineered against enumeration:

- `POST /api/account/register` always responds with the same generic success message regardless of outcome: existing email, existing username, captcha failure, honeypot trigger, rate-limit, domain-whitelist rejection — all look identical to a real success from the client's perspective. No mail is sent in the rejected cases.
- `GET /api/account/self-registration-info` returns the same all-defaults shape (`Enabled=false`) whether the realm has the feature off, doesn't exist at all, or is currently being configured. The SPA reads `Enabled` to decide between rendering the form vs. redirecting to `/login`.

The email-verification endpoint (`POST /api/account/register/verify-email`) is the exception — it returns real error codes for expired / used / unknown tokens, because by the time someone is consuming a token they already have it, and there is nothing left to enumerate.

### What's stored where

| Data | Location |
| --- | --- |
| Realm-settings document (the toggles above) | tenant DB, singleton document `RealmSettings` |
| Pending registration (address, hashed password, token hash, expiry, snapshotted groups / approval flag) | tenant DB, `mt_doc_pendingregistration` — a plain document, hard-deleted on verification or expiry, never event-sourced |
| User record | tenant DB, `mt_doc_applicationuser` + the user's event stream — created **at verification**, never before |
| Captcha secret (encrypted) | inside the `RealmSettings` document, encrypted with Data Protection |

### Known limitations (current MVP)

- **No dedicated "pending approvals" UI.** When admin-approval is required, the account is created `IsActive=false` at verification and an admin has to flip the flag from the regular user-edit modal. A filter chip on the user list for "pending approval" is a sensible follow-up.
- **No pre-submit username availability check.** The form surfaces username collisions through the generic 200-OK like every other rejection. An anonymous `GET /api/account/check-username/{name}` (rate-limited) would improve the UX without touching the anti-enumeration guarantees on email.
- **Email template is shared with the email-change flow.** Both reuse `EmailTemplate.EmailVerification`. A dedicated `EmailTemplate.SelfRegistrationVerify` with welcome wording is a quality-of-life improvement.

## Registration Fields

Controls **which identity fields are required when a user account is created** —
across every creation path (admin create/edit, public self-registration, native
passwordless registration). **Email is always required** and is the anchor every
other field is resolved against; it is not configurable.

Each of the other three fields is a uniform tri-state. The **default is
`Optional` for all three**, which is exactly the historical behaviour — a realm
that never touches this tab behaves as before (zero change).

| Field | `Off` | `Optional` | `Required` |
| --- | --- | --- | --- |
| **Username** | hidden; the username **is always the email** | shown; blank → the email | a non-empty username must be supplied |
| **First name** | not collected | shown, may be blank | must be supplied |
| **Last name** | not collected | shown, may be blank | must be supplied |

### Why configure it

- **Consumer apps** (e.g. a task-management app) stay email-only — leave
  everything `Optional` (or set `Username = Off`) for the lowest-friction
  passwordless sign-up.
- **Enterprise apps** typically want a real first/last name on every account —
  set them `Required`. This is coherent with enterprise tenants that disable
  self-registration, but it is enforced on *all* paths regardless.

### How it is enforced

- A missing **required** field is rejected on every creation path. On the admin
  and native endpoints it surfaces as a hard `400`; on the anti-enumeration
  self-registration endpoint it is folded into the uniform generic response.
- The check is **independent of whether the email already exists**, so it never
  leaks account existence.
- The resolved policy is published anonymously at `GET /api/app-info`
  (`RegistrationFields`), so native apps and the web register form render exactly
  the inputs the realm (or App) requires.

::: info Per-Application override + native clients
A single [Application](./applications#application-settings) can override this
policy (e.g. an Enterprise App requiring names inside a tenant whose realm
default is lenient). When an App requires a field, its **native clients must
collect and send it** — see
[Integrate → Native apps](../integrate/native-apps#required-identity-fields).
:::

::: warning Federation (SSO) is lenient
Just-in-time accounts created from an external IdP (OIDC/SAML) are **not** held
to the required-field policy today — they take whatever `given_name` /
`family_name` claims the IdP provides. Tightening this is a possible follow-up.
:::

## Dynamic Client Registration

Anonymous OAuth-client registration policy: master toggle, token lifetimes, GC TTL, rate limits, reserved-name blocklist. The companion per-API and per-Scope toggles live on [OAuth APIs](./oauth-apis) and [OAuth Scopes](./oauth-scopes) respectively — DCR is a **triple opt-in** by design.

Off by default. See the full feature page for when to enable it, what gets accepted, and the consent-screen `[unverified]` marker:

→ **[Dynamic Client Registration](./dynamic-client-registration)** (full feature page)

## Security (sign-in)

The realm's sign-in policy (ADR 0025; concept: [Sign-in levels](../concepts/sign-in-levels)). It is the **floor**: it applies to Modgud's own self-service portal, which every user of the realm shares, and every App inherits it. An App can only raise it under [App → Sign-in](./applications#application-settings) — a higher minimum level, fewer methods — never go below it.

| Field | Meaning |
|---|---|
| **Minimum level** (`MinimumLevel`) | `Single` or `Multi` — the level a sign-in must reach. Applies to Modgud's own portal and is the lowest level any App can require |
| **Administration minimum level** (`AdministrationMinimumLevel`) | The level a session needs for `/api/admin/*` (default `Multi`). Realm only; kept separate so end users of a code-only App are not pushed into 2FA by opening their profile. `Single` is meant for test and development realms; the UI warns about it |
| **Setup grace days** (`SetupGraceDays`) | How long a user without a second factor may keep signing in at `Single` to something that requires `Multi`. `0` = set up immediately |
| **First factors** | `Password`, `EmailCode`, `Passkey` — what the realm offers at all; an App can only offer a subset |
| **Second factors** | `Totp`, `EmailAfterPassword`. With `EmailAfterPassword` on, the e-mail code also stands in for a user's own second factor that is gone, and a user without a password confirms account changes — such as replacing a lost passkey — with a fresh e-mail sign-in (see [When the second factor is gone](../concepts/sign-in-levels#when-the-second-factor-is-gone)) |
| **E-mail fallback wait** (`EmailFallbackWaitHours`) | Hours after a password reset by e-mail during which the e-mail code does not stand in for a user's own second factor (default `24`, `0` = no wait, at most `720`). Realm only |
| **User's own factor not offered** (`OwnFactorNotOffered`) | `Ignore` or `RequireViaBrowser` — what happens when a user switched on a second factor that the App does not offer |

New realms are seeded with: minimum `Single`, administration minimum `Multi`, grace 14 days, password on, e-mail code off, passkey on, TOTP on, e-mail after password on, e-mail fallback wait 24 hours, `RequireViaBrowser`. A realm that never saved the section runs with the same values, except that the e-mail code is on when native grants are switched on for the realm or any App (see [Upgrading](../concepts/sign-in-levels#upgrading-from-0-14-and-earlier)). A policy that cannot be satisfied (`Multi` required, no way to reach it) is rejected on save. In a realm manifest the section lives under `Settings.SignIn`.

## Sessions

Browser and native clients deliberately use different policies:

| Policy | Default | Meaning |
| --- | --- | --- |
| Browser idle lifetime | 30 days | Sliding inactivity window for the shared realm SSO cookie |
| Browser absolute lifetime | 180 days | Hard limit from interactive sign-in; activity never extends it |
| Allow remember me | on | Whether a caller may request a browser-persistent cookie |
| Client-session idle lifetime | 30 days | Sliding window renewed when a native/OAuth app uses its refresh token |
| Client-session absolute lifetime | 365 days | Hard limit before the app must perform a new user sign-in |

Client-session values support 1–3650 days. Ten years is therefore valid for
low-risk consumer apps where forced periodic login would be disruptive.
Access tokens stay short-lived and independent of this setting.

Resolution order is **OAuth client → Application → Realm**. Empty App/client
fields inherit the next level. A client linked to several Applications uses
the strictest participating App policy unless the client has an explicit
override.

## Rate Limits

Multi-dimensional ceilings for this realm's public auth endpoints — per **target** (the mailbox: the defence), per **App** (the mail-cost brake, counted per mail sent and silent), per **client**, per **source** (a coarse, NAT-sized brake) and a silent **sign-ups-per-source** ceiling against address spraying. Each policy row shows the effective value per dimension; an empty cell inherits the shipped default, an overridden cell stores only that override. The page also carries the **source allowlist** (addresses / CIDR ranges exempt from the source dimensions only) and the **enforcement mode** (enforce, or log-only for rollout).

See [Rate limits](../platform/rate-limits) for the dimensions, the defaults per policy, the trusted-forwarder capability for backends-for-frontend, and the `429` contract.

Notes:

- Limits are **per realm** and can be overridden per [Application](./applications#application-settings).
- Counters are shared through Postgres, so several Modgud instances agree on every count; over-limit requests get `429 Too Many Requests` with `Retry-After` and a machine-readable body.
- A realm that still carries per-IP rules from before this model runs **log-only** until a mode is chosen; the old values are shown and can be removed on save.

## Account Deletion

Controls the account-deletion lifecycle for this realm — the self-service grace period and the admin recycle-bin retention. These replace the old hardcoded 7-day confirm-token window. The mechanics of both flows are documented under [Users → recycle bin & permanent erase](./users#recycle-bin-permanent-erase) and [Profile → Privacy](../end-user/profile#privacy).

### Fields

| Field | Default | Meaning |
| --- | --- | --- |
| **Grace period (days)** | 30 | Self-service window: after a user requests deletion they stay able to sign in and cancel for this many days, then the account is auto-erased. |
| **Reminder lead (days)** | 2 | How many days before the grace deadline the "your account is about to be deleted" reminder email is sent. Must be **less than** the grace period to ever fire. |
| **Admin retention (days)** | 30 | Recycle-bin window: how long an admin-deleted (deactivated) account is kept before it becomes eligible for auto-purge. An admin can restore or permanently delete it at any point during this window. |
| **Auto-purge** | on | When on, a scheduled job permanently erases recycle-bin accounts once their retention window elapses. When off, the bin is only emptied by explicit admin action (*Delete permanently*). |

::: info One job drives all three
A single scheduled sweep (`account-lifecycle-sweep`) does the work for the whole realm: it sends reminders, auto-erases self-service accounts past their grace deadline, and (when auto-purge is on) empties the admin recycle bin past retention. Changing these values takes effect on its next run.
:::

## Signing Keys

Every realm signs its OpenIddict **access tokens and id tokens** with its own
RSA-2048 key — a token signed for realm A cannot validate against realm B's
JWKS, so the keys are the cryptographic core of realm isolation. The key is
generated lazily on first token issuance; this tab lets a realm admin **rotate**
it on demand.

### Rotating the key

1. Open Administration → **Realm Settings** → tab **Signing Keys**.
2. Click **Rotate signing key** and confirm.

On rotation:

- A fresh RSA keypair is generated and becomes the **active** signing key — all
  *new* tokens are signed with it immediately.
- The previous key is **retired** but kept in the realm's JWKS and verification
  set for a **30-day overlap window**, so tokens issued just before the rotation
  (and resource servers that cache the JWKS) keep validating until they
  naturally expire / refresh.
- Once the overlap window elapses, the retired key is **hard-deleted** by the
  `signing-key-janitor` scheduled job (see [Scheduled Jobs](./scheduled-jobs)).
  The in-memory verification set drops it on its own as soon as the window
  passes, even before the janitor runs.

### Revoking a key (suspected compromise)

A plain rotation keeps the previous key **trusted for 30 days** — whoever holds
that private key can still sign tokens the realm and its resource servers
accept. If a key may be compromised, revoke it:

- **Rotate and revoke current key** — rotates and revokes the key that was
  active until now.
- **Revoke retired keys** — revokes every retired key still inside its overlap
  window, for a compromise discovered after an ordinary rotation. The active key
  is untouched.

A revoked key leaves the verification set and the JWKS at once. Every token it
signed stops working — access and refresh tokens (reference tokens too, their
stored payload is signed), ID tokens and logout tokens — so users and clients
have to sign in again. Other API instances pick the revocation up within about
a minute; until then they may still sign or accept with the old key. The
[Auth Log](./auth-log) records a *Signing key revoked* entry per key, and the
`signing-key-janitor` deletes revoked keys on its next run. Resource servers
that cache the JWKS keep trusting the revoked key until they refresh it.

Recovery CLI: `recover rotate-signing-key --realm <slug> --revoke-previous`
and `recover revoke-retired-signing-keys --realm <slug>`.

::: warning When to rotate
Rotate as scheduled hygiene — not casually. On **suspected key exposure**
revoke instead of only rotating (see above).
Resource servers that cache the JWKS very aggressively (longer than typical)
may briefly reject freshly-signed tokens until they refresh their key set. The
30-day overlap is sized so a normally-behaving RS (which refreshes its JWKS far
more often) never sees an interruption.
:::

::: info Operator alternative
Rotation can also be triggered from the recovery CLI without UI access:
`recover rotate-signing-key --realm <slug>`. Both paths write an entry to the
[Auth Log](./auth-log).
:::

Permission: `realm-settings:write` (the `realm:admin` bypass grants it).

## Branding (separate page)

Branding lives on its own page under Platform — go to
**Platform → Customization → Branding**. It writes a sub-document on
the same `RealmSettings` doc but isn't surfaced as a tab here today.

→ **[Customization — Branding](../platform/branding)**
