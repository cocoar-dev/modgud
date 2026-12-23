# AGENTS.md

Modgud is a multi-tenant Identity Provider: cookie-based login plus an
OAuth 2.0 / OpenID Connect server (OpenIddict) with database-per-realm
tenancy, OAuth client/scope/API admin, sessions with device tracking,
GDPR self-service and per-resource permission gating.

## Layout

- `src/dotnet/`: backend, ASP.NET Core 10 + Marten + Wolverine + OpenIddict
  ([README](src/dotnet/README.md)). Package versions: `src/dotnet/Directory.Packages.props`.
- `src/frontend-vue/`: admin SPA, Vue 3 + Pinia + `@cocoar/vue-ui` + AG Grid
  + SignalR ([README](src/frontend-vue/README.md)).
- `docs/`: VitePress docs, published and served in-app. User-visible
  behaviour changes update the matching page (see `CONTRIBUTING.md`).

## Backend gotchas

- **Tenancy:** every injected `IDocumentSession` is tenant-scoped by
  `TenantedSessionFactory`, which reads `HttpContext.Items["TenantId"]` set by
  `RealmMiddleware`. There is no fallback tenant: without a resolved realm the
  factory throws. Background work enters its realm with `TenantContext.Enter(...)`;
  deployment-wide state goes through `IGlobalStore`. Each realm is its own
  PostgreSQL database `<master-db>_<slug>`.
- **Permissions:** `<resource>:<action>` (e.g. `user:read`); the app is implicit
  because a role belongs to one App. Evaluation order: `realm:admin` → exact
  match → `<resource>:admin` (`PermissionEvaluator` in
  `Modgud.Permissions.Abstractions`). Endpoints gate with
  `.RequiresPermission("...")`. Pure RBAC: row-level access stays in the
  consuming app (`docs/concepts/abac.md`).
- **Configuration:** `src/dotnet/Modgud.Api/data/configuration.json`, then the
  gitignored `configuration.local.json`, then environment variables
  (case-insensitive binding).
- **First installation** has no anonymous `/setup`: `recover install-link` issues
  a one-time URL (`docs/getting-started/first-time-setup.md`). `recover
  bootstrap-admin` restores an admin in an existing realm.

## Frontend conventions

- Admin sidebar gating lives in `src/frontend-vue/src/router/admin-navigation.ts`:
  `requirePermissions[]` per item, mirroring the backend permission strings exactly.
- Reuse the composables in `src/frontend-vue/src/composables/` (`useEntityService`
  for CRUD + SignalR change streams, `useHttpClient`, `useUI`); URL-fragment
  modals use `useRoutedModals` from `@cocoar/vue-fragment-parser`.

## SignalARRR skill

SignalARRR ships its documentation as an agent skill inside the server package.
Install it once per clone (lands in the gitignored `.agents/skills/signalarrr`,
symlinked into `.claude/skills`): `dotnet tool install --global agentskills-cli`,
then `agentskills-cli add Cocoar.SignalARRR.Server` from the repository root.

## Databases (must always hold)

Start a backend, run migrations, seeds, recovery commands or DB-backed tests
only against a development database you own. Before startup, verify the
**resolved** `StartUpConfiguration` target (host, port, database) as described in
[developing-locally](docs/contribute/developing-locally.md); if you cannot, do not
start. Never reuse a connection string from a running deployment.

## Build and test

Run and setup: [docs/contribute/developing-locally.md](docs/contribute/developing-locally.md).
What CI runs (`.github/workflows/ci.yml`), PRs target `develop`:

```bash
# Backend, in src/dotnet (Modgud.Api.Tests needs Docker for Testcontainers,
# or MODGUD_TEST_POSTGRES_CONNECTION_STRING for an explicit dev database)
dotnet build Modgud.slnx
dotnet test Modgud.slnx
# Fast: pure units only, from the repo root
dotnet test src/dotnet/Modgud.Tests.Unit/Modgud.Tests.Unit.csproj --no-restore

# Frontend, in src/frontend-vue
pnpm type-check
pnpm build

# Docs, in docs
pnpm build:all

# Workflow scripts, from the repo root
node --test .github/scripts/*.test.cjs
```
