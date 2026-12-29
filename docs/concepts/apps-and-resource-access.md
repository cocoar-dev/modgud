# Apps and resource_access

This page explains the mental model behind Modgud's permission system:
what an "App" is, how it relates to OAuth concepts, how Modgud's own
audience-keyed authorization claim — shaped like Keycloak's nested
`resource_access` format for familiarity — works at the token boundary,
and how the permission resolver gets from a logged-in user to a
concrete answer.

## The four-axis model

OAuth/OIDC officially knows four roles: Resource Owner (the user),
Client, Authorization Server, Resource Server. Modgud adds a fifth
concept that the OAuth spec doesn't model — the **App**.

```
                          Realm
                            │
                ┌───────────┴───────────────┐
                │                            │
            Identity                       Apps
                │                       (the IAM axis)
   ┌────────────┼─────────────┐          │
   │            │             │     ┌────┼─────────────┐
 Users       Groups      PermRoles  │    │             │
                                   App  Resources    Roles
                                                 (per app)
                                    │
                            ┌───────┼───────┐
                            │       │       │
                       OAuth      OAuth   Scopes
                       Clients    APIs    (per app)
                       (n:m)      (1:n)
```

Why an App layer? Because in OAuth a **Resource Server** is just a
Resource Server — `acme-api` is one thing. But organisationally, "Acme
as a product" might be many resource servers (api, search, files),
share resources/roles across them, and need a coherent permission
story regardless of which microservice the user is hitting. **The App
is the organisational clamp.**

| Concept | Purpose | OAuth analog |
| --- | --- | --- |
| **App** | Organisational identity for a SaaS product, owns Resources + Roles | none (IAM-specific) |
| **OAuth Client** (`OAuthApplication`) | Identity that requests tokens (frontend, CLI, mobile) | OAuth Client |
| **OAuth API** (`OAuthApi`) | Identity that authenticates as a resource server | OAuth Resource Server |
| **OAuth Scope** | What a token may do (gross-grained) | OAuth Scope |
| **Group** | Org-level user collection (mailing-list semantics) | none |
| **PermissionRole** | Bundle of permissions for one app | Role |
| **Permission** | Smallest unit, shape `<resource>:<action>` within an app catalog | Permission |

Every artefact below the realm sits on one of these axes. App-scoped
artefacts (`PermissionRole.AppId`, `OAuthScope.AppId`,
`OAuthApi.AppId`) reach back up to the App. `Group.BoundTo` assigns a
group to one or more Apps: its effective members belong to those Apps'
Principal scopes, and its roles are active there.

This also supports pure assignment groups. A group with `BoundTo =
["acme"]` and no roles grants no permission, but its effective members
still belong to Acme's Principal scope. Modgud therefore needs no second
per-user or per-position App-assignment list. The `"*"` binding assigns
the group to every App in the realm.

An App can also [admit only assigned users](../admin/applications#restricting-access):
Modgud then issues tokens for it only to members of a group that names it.
Here the `"*"` binding does not count.

## The App's second facet: a login experience (ADR-0011)

The permission clamp above is the App's *first* facet. Since ADR-0011 an
App is also a **soft origin/login facet** within the realm: an optional
own subdomain, branding, email branding, and sparse per-app overrides of
self-registration / native-grant / DCR / CIMD policy.

The key word is **soft**. The realm (tenant) stays the **hard** boundary —
own database, signing keys, OIDC issuer, user pool, apex. An App does not
get its own user pool or its own issuer: all apps in a realm share one
account namespace (one `sub` everywhere, no shadow users), and a request
on an App subdomain still mints tokens under the **tenant's** canonical
issuer (the realm primary domain). The App only changes the *experience*
(which host serves login, what it's branded as, whether unknown emails can
self-register) — never the identity of the user behind it.

Resolution is by signal, ordered in time: **Host** (an App subdomain pins
the App) → **`client_id`** (a client's `AppIds`) → **scope/audience**. The
first signal wins and later signals must be consistent with it (Host pins
App X + a `client_id` for App Y → rejected). The settings themselves live
in a tenant-scoped `ApplicationSettings` document and merge field-by-field
over the realm defaults. See [Admin → Applications](../admin/applications#application-settings).

## Why apps and resource servers aren't 1:1

Two real-world deviations from "one App = one Resource Server":

**Microservice apps.** Acme's backend might be split into `acme-api`,
`acme-search`, `acme-files`. All three are different OAuth API
identities (each with its own secret, its own audit identity), but
they share the same App `acme` — so a user is `Editor in Acme` and
that role works regardless of which microservice handles a given HTTP
request.

**Multi-app frontends.** A unified webshop frontend might call into a
`shop` app, a `payments` app, and an `inventory` app. The frontend has
*one* OAuth Client (one user-facing identity), but the client is
linked to all three Apps via its `AppIds` list. That link makes the
Apps' scopes requestable; when the request targets registered OAuth
APIs in those Apps and includes `roles` and/or `permissions`, the
issued token can carry one `resource_access` block per targeted API
Audience. Each backend reads its own block.

The two flexibilities together let Modgud represent any reasonable
architecture without forcing you into "everything is one app" or
"split everything into separate clients".

## Permission resolution: step by step

Given a `(userId, appSlug)` pair (e.g. `(alice, "acme")`), what
permissions does the user effectively hold?

```
1. BFS user → groups        (transitive: User in A; A in B; A and B both count)
2. Filter groups            (g.BoundTo contains "*" OR appSlug)
3. Collect role IDs         (g.RoleIds for each surviving group)
4. Load roles               (drop deleted)
5. Filter to this app       (r.AppId == app.Id  OR  r.IsRealmAdmin)
6. For each role: resolve PermissionIds → catalog strings
                              ("invoice:read", "invoice:write", …)
7. Distinct → result
```

Two filters, not one: BoundTo on the group, AppId on the role. They
serve different purposes — BoundTo is "is this group active here?",
AppId is "is this role about this app?".

The resolver lives in
`Modgud.Authorization.Services.PermissionService`. It runs IdP-side
for both consumers, but the bypass tiers (`realm:admin`, `<r>:admin`)
are handled differently by each:

- **In-process gates** (`.RequiresPermission(...)`) get the raw
  markers back from the resolver and check them lazily at gate time —
  `realm:admin` or `<r>:admin` in the user's permission set is enough
  to pass, with no expansion into concrete strings.
- **The per-Audience `resource_access` block** at the token boundary
  bypass-pre-expands those same markers into concrete catalog strings
  before emission (see below), so token consumers never have to
  special-case them.

## The token shape

When a user logs in via an OAuth Client entitled to the `billing` and
`shipping` Apps, requests scopes targeting the registered audiences
`billing-api` and `shipping-api`, and receives the appropriate claim
scopes, the access-token principal contains a nested claim shaped like
Keycloak's `resource_access` format:

```json
{
  "sub":   "abc123…",
  "email": "alice@example.com",
  "name":  "Alice",

  "resource_access": {
    "billing-api": {
      "roles": ["Editor"],
      "permissions": ["invoice:read", "invoice:write"]
    },
    "shipping-api": {
      "roles": ["Viewer"],
      "permissions": ["shipment:read"]
    }
  }
}
```

Each resource server reads its own exact Audience block. The Billing
API sees `resource_access["billing-api"]`; the Shipping API sees
`resource_access["shipping-api"]`. Both blocks may be present
side-by-side in a multi-audience claim, but each authentication scheme
projects only its configured Audience.

The `Modgud.AspNetCore.ResourceServer` authentication handlers take the
matching audience block and project its roles onto `ClaimTypes.Role`, so
`[Authorize(Roles="Editor")]` works out of the box without global claims
state or per-endpoint plumbing.

### What gets emitted is opt-in by scope

- A block is considered only when an `aud` value resolves to a
  registered OAuth API linked to an App.
- `scope=roles` → emit the `roles` array per Audience block.
- `scope=permissions` → emit the `permissions` array per Audience
  block (bypass-pre-expanded and narrowed to that RS's
  `OAuthApi.PermissionIds` subset).

Without either claim scope, or without a matching registered API
audience, the entire `resource_access` claim is omitted. Clients ask
for exactly what they need; tokens stay lean. JWT access tokens carry
the claim directly, reference tokens retain it in their server-side
payload for authorized introspection, and UserInfo returns the same
eligible block.

### Per-RS subset narrowing

Each `resource_access` block is narrowed to the OAuthApi's declared
`PermissionIds` subset of the App's catalog. A microservice within a
multi-resource-server App only sees the permissions it declared as
its gating surface — strings from a sibling microservice within the
same App are excluded. No cross-RS leaks.

## What's *not* in the token

A few things are deliberately absent from UserInfo:

- **Group memberships.** Organisational signal, not authorisation.
  Also app-scoped via BoundTo, which UserInfo's flat shape can't
  express cleanly. Groups stay IAM-side.
- **Blocks for audiences the token does not target.** An App link
  controls which App-scoped scopes the client may request; only the
  resulting registered OAuth API audiences become `resource_access`
  keys.
- **`realm:admin` as a literal string.** It's bypass-pre-expanded
  into concrete catalog strings before emission, so consumers do
  straight exact-match without needing to mirror the evaluator's
  bypass logic.

Anything that's "what may this user do" and stable enough to ride
along with the identity → goes in the token. Group memberships and
other organisational signal → IAM admin endpoints.

## Design decisions worth knowing

These are non-obvious choices the resolver makes. Knowing them avoids
"why doesn't this work" moments:

**`Group.BoundTo = []` ≠ `BoundTo = ["*"]`.** Empty means *dormant for
permission purposes* — the group exists for org/mailing-list reasons
but contributes zero to authorisation. Wildcard means *active in every
app* (rare, mostly the realm-admin group).

**Permissions are not cascaded when BoundTo changes.** Removing an app
from `BoundTo` *deactivates* the group in that app — it does NOT strip
the group's roles. You can re-add the app and the group is immediately
active again. Reduces accidental data loss in admin operations.

**`Role.AppId` is fixed.** Once a role is created, its app affiliation
cannot change — moving permissions across apps means cloning the role
under a new AppId. Rare operation, easy to spot in audit logs.

**Bypass tiers are pre-expanded server-side.** Token consumers never
see `realm:admin` or `<r>:admin` as literal strings — Modgud expands
them into the concrete catalog entries before emission. The client
just checks `permissions.includes("invoice:write")` and is done.

**`OAuthApplication.AppIds` is `n:m` (a client can be entitled to
scopes from many apps).** **`OAuthApi.AppId` is `1:1` (a resource
server belongs to one app).** The client link does not itself create
claim blocks; requested scopes/resources create token audiences, and
each registered audience resolves through its API to exactly one App.
The asymmetry supports one frontend calling many resource servers
without muddling each server's catalog and audit context.

## Glossary

- **Realm** — top-level tenant. Own database, own users, own apps.
- **App** — organisational identity for a SaaS product within a
  realm.
- **OAuth Client** — token requester. Has `AppIds: List<Guid>`
  (n:m).
- **OAuth API** — token-validating server identity. Has
  `AppId: Guid` (1:1).
- **OAuth Scope** — gross-grained capability claim. Has
  `AppId: Guid?` (null = global, e.g. `openid`).
- **Group** — user collection. Has `BoundTo: string[]` (which apps
  it's active in).
- **PermissionRole** — bundle of permissions. Has `AppId: Guid?`
  (null when `IsRealmAdmin = true`).
- **Permission** — `<resource>:<action>` string within one App's
  catalog. App context is implicit from the catalog container.
- **`resource_access`** — Modgud's own token-bound authorization
  claim, shaped like Keycloak's nested format and keyed by exact OAuth
  API Audience, with scope-gated roles and bypass-pre-expanded
  permissions narrowed per resource server.
