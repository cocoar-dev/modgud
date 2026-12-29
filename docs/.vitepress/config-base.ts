import llmstxt from 'vitepress-plugin-llms'
import { createRequire } from 'node:module'
import { execSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'
import path from 'node:path'
import fs from 'node:fs'

const require = createRequire(import.meta.url)
const dirname = path.dirname(fileURLToPath(import.meta.url))

// llms.txt / llms-full.txt are consumed out of band (agents fetching the
// URL directly, no repo checkout in hand) — a provenance line lets a
// consumer tell how stale their copy is. `git` is only ever available
// when this file runs from a real checkout (public docs build, local
// `pnpm dev`/`build`); the in-app Docker stage `COPY`s docs/ without
// `.git`, so this must degrade to 'unknown' rather than fail the build.
function gitShortSha(): string {
  try {
    return execSync('git rev-parse --short HEAD', { cwd: dirname, stdio: ['ignore', 'pipe', 'ignore'] })
      .toString()
      .trim() || 'unknown'
  } catch {
    return 'unknown'
  }
}

const buildDate = new Date().toISOString().slice(0, 10)
// No cheap version source exists at this point: there's no VERSION file
// or package.json version field, and GitVersion needs its CLI + full
// history, which isn't cheaply available in every build context this
// file runs in (see gitShortSha above). CI sets DOCS_VERSION (the
// `vX.Y` docs slot computed in cd-release.yml, or the manual version
// input in cd-deploy-docs.yml) for a real build; local/dev builds have
// no such env var, so the segment is omitted rather than guessed.
const docsVersion = process.env.DOCS_VERSION
const llmsTxtProvenance = `Generated: ${buildDate} · Source commit: ${gitShortSha()} · Product: Modgud · Canonical: https://docs.cocoar.dev/modgud/${docsVersion ? ` · Version: ${docsVersion}` : ''}`

// Shared raw config used by both the public site (`config.ts`) and
// the in-app variant (`config.in-app.ts`).
//
// Why raw (not `defineConfig(...)` wrapped, and not run through
// `withMermaid`) — VitePress 1.6 + vitepress-plugin-mermaid silently
// loses keys when you spread `withMermaid(defineConfig({...}))` and
// then layer overrides on top. `base`, `outDir`, `nav`, `rewrites`,
// `footer` all disappeared from the in-app build, producing a site
// identical to the public one. Keeping this object plain lets both
// entry points spread it cleanly and apply their own deltas before
// wrapping.
export const baseConfig = {
  title: 'Modgud',
  description: 'Multi-Tenant Identity Provider — OAuth 2.0 / OpenID Connect, multi-app permissions, granular RBAC, GDPR-ready.',
  lang: 'en-US',

  // Localhost / *.local references in the quickstart and troubleshooting
  // sections are intentional examples, not broken links.
  ignoreDeadLinks: [
    /^https?:\/\/localhost/,
    /^https?:\/\/127\.0\.0\.1/,
    /^https?:\/\/[a-z0-9.-]+\.(?:dev|local|localhost|invalid)/,
  ],

  head: [
    ['link', { rel: 'icon', type: 'image/svg+xml', href: '/logo_light.svg' }],
    ['link', { rel: 'alternate', type: 'text/plain', href: '/llms.txt', title: 'LLM documentation (summary)' }],
    ['link', { rel: 'alternate', type: 'text/plain', href: '/llms-full.txt', title: 'LLM documentation (full)' }],
  ],

  vite: {
    plugins: [llmstxt({
      excludeUnnecessaryFiles: false,
      ignoreFiles: ['changelog.md'],
      // Replicates the plugin's default llms.txt layout (see
      // defaultLLMsTxtTemplate in vitepress-plugin-llms/dist/index.js)
      // with one line of provenance metadata inserted after the
      // description. `{description}` already arrives with its own
      // leading `> ` from the plugin, so the blockquote marker for our
      // line is written directly in the template. Only llms.txt takes a
      // template — llms-full.txt is a plain concatenation of page
      // content with no template hook in this plugin version.
      customLLMsTxtTemplate: `# {title}

{description}

> {provenance}

{details}

## Table of Contents

{toc}`,
      customTemplateVariables: {
        provenance: llmsTxtProvenance,
      },
    })],
    // Mermaid 11.x depends on dayjs which is CJS-only — dayjs's package.json
    // has `main: "dayjs.min.js"` (CJS) and no `"exports"` field, so a
    // bare `import dayjs from 'dayjs'` lands on the CJS file. In Vite's
    // dev mode the browser then gets a default-import that fails because
    // CJS modules don't expose `default`. Route every dayjs import to the
    // ESM build that ships in the same package. Production build is
    // unaffected (rollup handles CJS fine).
    resolve: {
      // Exact-match regex so only the bare `import dayjs from 'dayjs'`
      // is rewritten — sub-paths like `dayjs/plugin/isoWeek` must
      // resolve normally.
      alias: [
        { find: /^dayjs$/, replacement: require.resolve('dayjs/esm/index.js') },
      ],
    },
    optimizeDeps: {
      include: ['dayjs'],
    },
  },

  themeConfig: {
    logo: {
      light: '/logo_light.svg',
      dark: '/logo_dark.svg',
    },
    // Persona-explicit nav. Order mirrors a typical visitor journey:
    // discover (Get Started) → understand (Concepts) → run (Operate) →
    // configure (Administer) → integrate apps → support end-users →
    // look things up (Reference) → contribute. /admin/ and /end-user/
    // URL prefixes are intentionally preserved (familiar; widely
    // linked); the sidebar text reflects the persona.
    nav: [
      { text: 'Get Started', link: '/getting-started/' },
      { text: 'Concepts', link: '/concepts/apps-and-resource-access' },
      { text: 'Operate', link: '/operate/deployment' },
      { text: 'Administer', link: '/admin/' },
      { text: 'Integrate', link: '/integrate/resource-server' },
      { text: 'User Help', link: '/end-user/' },
      { text: 'Reference', link: '/reference/oauth-api' },
      { text: 'Contribute', link: '/contribute/developing-locally' },
      { text: 'Decisions', link: '/decisions/' },
      { text: 'Roadmap', link: '/roadmap' },
      { text: 'LLM Docs', link: '/llms.txt', target: '_blank' },
    ],

    sidebar: {
      '/getting-started/': [
        {
          text: 'Get Started',
          items: [
            { text: 'Overview', link: '/getting-started/' },
            { text: 'Quickstart (Docker)', link: '/getting-started/quickstart' },
            { text: 'Requirements', link: '/getting-started/requirements' },
            { text: 'Features', link: '/getting-started/features' },
            { text: 'First-time setup', link: '/getting-started/first-time-setup' },
            { text: 'Single-tenant mode', link: '/getting-started/single-tenant-mode' },
          ],
        },
      ],
      '/concepts/': [
        {
          text: 'Concepts',
          items: [
            { text: 'Glossary', link: '/concepts/glossary' },
            { text: 'Apps & resource_access', link: '/concepts/apps-and-resource-access' },
            { text: 'Realms (Multi-Tenant)', link: '/concepts/realms' },
            { text: 'Control Plane / Data Plane', link: '/concepts/control-plane' },
            { text: 'Authentication', link: '/concepts/authentication' },
            { text: 'Sign-in levels', link: '/concepts/sign-in-levels' },
            { text: 'Test accounts', link: '/concepts/test-accounts' },
            { text: 'Authorization (RBAC)', link: '/concepts/groups-and-authorization' },
            { text: 'Permissions & gating', link: '/concepts/permissions' },
            { text: 'Auto-Membership', link: '/concepts/auto-membership' },
            { text: 'ABAC and the IAM boundary', link: '/concepts/abac' },
            { text: 'OAuth & OIDC', link: '/concepts/oauth' },
            { text: 'Dynamic Client Registration', link: '/concepts/dynamic-client-registration' },
            { text: 'Sessions & Tokens', link: '/concepts/tokens' },
            { text: 'Security model', link: '/concepts/security-model' },
          ],
        },
      ],
      '/operate/': [
        {
          text: 'Operate',
          items: [
            { text: 'Docker & Deployment', link: '/operate/deployment' },
            { text: 'Backend layout', link: '/operate/backend-architecture' },
            { text: 'Persistence (Marten)', link: '/operate/database' },
            { text: 'Multi-tenancy / Realms', link: '/operate/realms' },
            { text: 'Observability', link: '/operate/observability' },
            { text: 'Recovery CLI', link: '/operate/recovery-cli' },
            { text: 'Key material', link: '/operate/key-material' },
            { text: 'Supply-chain verification', link: '/operate/supply-chain' },
            { text: 'Feature Flags', link: '/operate/feature-flags' },
          ],
        },
      ],
      '/admin/': [
        {
          text: 'Administer (Realm-Admin)',
          items: [
            { text: 'Overview', link: '/admin/' },
          ],
        },
        {
          text: 'Identity & Access',
          items: [
            { text: 'Users', link: '/admin/users' },
            { text: 'Service Accounts', link: '/admin/service-accounts' },
            { text: 'Positions & Terminals', link: '/admin/positions' },
            { text: 'Positions — the Concepts', link: '/admin/positions-concepts' },
            { text: 'Roles', link: '/admin/roles' },
            { text: 'Groups', link: '/admin/groups' },
          ],
        },
        {
          text: 'OAuth & Federation',
          items: [
            { text: 'OAuth Clients', link: '/admin/oauth-clients' },
            { text: 'OAuth Scopes', link: '/admin/oauth-scopes' },
            { text: 'OAuth APIs (Resource Servers)', link: '/admin/oauth-apis' },
            { text: 'Invite Codes', link: '/admin/invite-codes' },
            { text: 'Dynamic Client Registration', link: '/admin/dynamic-client-registration' },
            { text: 'Client ID Metadata Documents', link: '/admin/client-id-metadata-documents' },
            { text: 'Login Providers', link: '/admin/login-providers' },
          ],
        },
        {
          text: 'Realm',
          items: [
            { text: 'Applications', link: '/admin/applications' },
            { text: 'Realms', link: '/admin/realms' },
            { text: 'Configuration Drafts', link: '/admin/configuration-drafts' },
            { text: 'Declarative Realm Provisioning', link: '/admin/realm-provisioning' },
            { text: 'Realm Settings', link: '/admin/realm-settings' },
            { text: 'Logs (Security & Audit)', link: '/admin/auth-log' },
            { text: 'Scheduled Jobs', link: '/admin/scheduled-jobs' },
            { text: 'Change Requests', link: '/admin/change-requests' },
          ],
        },
      ],
      '/platform/': [
        {
          text: 'Platform',
          items: [
            { text: 'Overview', link: '/platform/' },
          ],
        },
        {
          text: 'Customization',
          items: [
            { text: 'Branding', link: '/platform/branding' },
            { text: 'Transactional email', link: '/platform/email-customization' },
            { text: 'Asset Library', link: '/platform/assets' },
            { text: 'Pages (Beta)', link: '/platform/pages' },
          ],
        },
        {
          text: 'Operations',
          items: [
            { text: 'Inbox', link: '/platform/inbox' },
            { text: 'Inbox settings', link: '/platform/inbox-settings' },
            { text: 'Settings', link: '/platform/settings' },
            { text: 'Rate limits', link: '/platform/rate-limits' },
          ],
        },
      ],
      '/integrate/': [
        {
          text: 'Integrate',
          items: [
            { text: 'Resource server (.NET)', link: '/integrate/resource-server' },
            { text: 'SaaS app walkthrough', link: '/integrate/saas-walkthrough' },
            { text: 'Modgud Management API', link: '/integrate/management-api' },
            { text: 'Application change feed', link: '/integrate/application-change-feed' },
            { text: 'Secure an MCP server', link: '/integrate/mcp-server' },
            { text: 'Native apps (iOS / mobile)', link: '/integrate/native-apps' },
            { text: 'OAuth / OpenIddict', link: '/integrate/oauth' },
            { text: 'Cookies & sessions', link: '/integrate/cookies-and-sessions' },
            { text: 'Login flows', link: '/integrate/login-flows' },
            { text: 'Login providers (OIDC federation)', link: '/integrate/login-providers' },
            { text: '2FA (TOTP, Email, Passkey)', link: '/integrate/two-factor' },
            { text: 'Position terminals (consumer contract)', link: '/integrate/position-terminals' },
          ],
        },
      ],
      '/end-user/': [
        {
          text: 'User Help',
          items: [
            { text: 'Overview', link: '/end-user/' },
            { text: 'First steps', link: '/end-user/first-steps' },
            { text: 'Sign in', link: '/end-user/sign-in' },
            { text: 'Password', link: '/end-user/password' },
            { text: 'Two-factor', link: '/end-user/two-factor' },
            { text: 'Passkey', link: '/end-user/passkey' },
            { text: 'Profile', link: '/end-user/profile' },
          ],
        },
      ],
      '/reference/': [
        {
          text: 'API Reference',
          items: [
            { text: 'OAuth Endpoints', link: '/reference/oauth-api' },
            { text: 'Auth Endpoints', link: '/reference/auth-api' },
            { text: 'Admin Endpoints', link: '/reference/admin-api' },
            { text: 'Realm Endpoints', link: '/reference/realm-api' },
          ],
        },
      ],
      '/contribute/': [
        {
          text: 'Contribute',
          items: [
            { text: 'Developing locally', link: '/contribute/developing-locally' },
            { text: 'Local CI iteration', link: '/contribute/local-ci' },
          ],
        },
        {
          text: 'Testing',
          items: [
            { text: 'Overview', link: '/contribute/testing/' },
            { text: 'Automated tests', link: '/contribute/testing/automated-tests' },
            { text: 'Pinned-by-design', link: '/contribute/testing/pinned-by-design' },
            { text: 'Manual smoke checklist', link: '/contribute/testing/manual-checklist' },
          ],
        },
      ],
      '/decisions/': [
        {
          text: 'Architecture decisions',
          items: [
            { text: 'Overview & number map', link: '/decisions/' },
            { text: '0001 · OAuth / MCP client registration', link: '/decisions/0001-oauth-mcp-client-registration' },
            { text: '0002 · Public origin derived (superseded)', link: '/decisions/0002-public-origin-derived' },
            { text: '0003 · Hybrid persistence', link: '/decisions/0003-persistence-hybrid-event-sourcing-and-documents' },
            { text: '0004 · Database per realm', link: '/decisions/0004-tenancy-database-per-realm' },
            { text: '0005 · Permission model', link: '/decisions/0005-permission-model-catalog-rbac' },
            { text: '0006 · Identity hub, not proxy', link: '/decisions/0006-identity-hub-not-federation-proxy' },
            { text: '0007 · Access-token format', link: '/decisions/0007-access-token-format' },
            { text: '0008 · CIMD', link: '/decisions/0008-cimd-client-id-metadata-documents' },
            { text: '0009 · Per-client WebAuthn RP-ID', link: '/decisions/0009-per-client-webauthn-rp-id' },
            { text: '0010 · Native cookieless grants', link: '/decisions/0010-native-cookieless-token-grants' },
            { text: '0011 · Application tier', link: '/decisions/0011-application-tier-origin-facet' },
            { text: '0012 · Invite-code self-registration', link: '/decisions/0012-invite-code-self-registration' },
            { text: '0013 · PageBuilder page variants', link: '/decisions/0013-pagebuilder-page-variants' },
            { text: '0014 · Customization core first', link: '/decisions/0014-customization-core-before-page-builder' },
            { text: '0015 · Positions & shared terminals', link: '/decisions/0015-positions-terminals-staffing-shared-device-model' },
            { text: '0016 · Position policy & binding', link: '/decisions/0016-position-policy-binding-control-plane' },
            { text: '0017 · Staged configuration', link: '/decisions/0017-staged-configuration-draft-mode' },
            { text: '0018 · Registration before proof', link: '/decisions/0018-registration-before-proof' },
            { text: '0019 · Caller context & rate limits', link: '/decisions/0019-caller-context-and-rate-limiting' },
            { text: '0020 · Device-aware login throttling', link: '/decisions/0020-device-aware-login-throttling' },
            { text: '0021 · Back-channel logout', link: '/decisions/0021-back-channel-logout' },
            { text: '0022 · Two-instance operation', link: '/decisions/0022-two-instance-operation' },
            { text: '0023 · Public origin is declared', link: '/decisions/0023-public-origin-is-declared' },
            { text: '0024 · Manifests identify by id', link: '/decisions/0024-a-manifest-identifies-by-id-never-by-name' },
            { text: '0025 · Sign-in assurance', link: '/decisions/0025-sign-in-assurance-is-required-by-the-target-app' },
            { text: '0026 · Test accounts', link: '/decisions/0026-test-accounts' },
            { text: '0027 · Apps can require assignment', link: '/decisions/0027-an-app-can-require-assignment' },
          ],
        },
      ],
    },

    socialLinks: [
      { icon: 'github', link: 'https://github.com/cocoar-dev/modgud' },
    ],

    search: {
      provider: 'local' as const,
    },

    outline: {
      label: 'On this page',
    },

    footer: {
      message: 'Released under the Apache-2.0 License.',
      copyright: 'Copyright 2025-present Cocoar',
    },
  },

  mermaid: {},

  mermaidPlugin: {
    class: 'mermaid',
  },

  // vitepress-plugin-llms only templates llms.txt (customLLMsTxtTemplate
  // above) — llms-full.txt is a plain concatenation of page content with
  // no template hook in this plugin version, so it ships with no
  // provenance at all unless we add it ourselves. `buildEnd` runs after
  // the plugin has written both files, for both the public build
  // (config.ts) and the in-app build (config.in-app.ts), since both
  // spread this object into `defineConfig` — `siteConfig.outDir` is
  // already resolved to the right directory for whichever one is
  // running (dist/ vs dist-in-app/, the latter set via the `--outDir`
  // CLI flag, see config.in-app.ts).
  async buildEnd(siteConfig: { outDir: string }) {
    const fullPath = path.join(siteConfig.outDir, 'llms-full.txt')
    if (!fs.existsSync(fullPath)) return
    const header = `# ${baseConfig.title}\n\n> ${llmsTxtProvenance}\n\n`
    fs.writeFileSync(fullPath, header + fs.readFileSync(fullPath, 'utf-8'))
  },
}
