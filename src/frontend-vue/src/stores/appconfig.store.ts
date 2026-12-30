import { defineStore } from 'pinia'
import { ref } from 'vue'
import { SIGN_IN_TIMEOUT_MS, useHttpClient } from '@/composables/useHttpClient'

/**
 * UI configuration from the server — loaded once at startup. Sourced from
 * the anonymous /api/app-info endpoint, which RealmMiddleware has already
 * resolved to a tenant by the time it returns: IsControlPlane reflects the
 * realm of the host the SPA was loaded from.
 */
export interface BrandingConfig {
  ProductName: string | null
  LogoUrl: string | null
  FaviconUrl: string | null
  PrimaryColor: string | null
}

/** Application-only Cocoar tokens, inherited solely by mounted custom pages. */
export interface PageThemeConfig {
  AccentColor: string | null
  ErrorColor: string | null
  ButtonRadiusPx: number | null
  InputRadiusPx: number | null
  CardRadiusPx: number | null
  BodyFontFamily: string | null
  TitleFontFamily: string | null
}

/**
 * Operator-level feature toggles. System-wide (set in configuration.json /
 * ENV), not per-tenant. Source of truth is the backend AppSettings.Features
 * block. Defaults below are the SAFE-OFF state — if /api/app-info ever fails
 * the SPA falls back to "everything dark".
 */
export interface FeatureFlags {
  PageBuilder: boolean
  PositionTerminals: boolean
}

/**
 * Resolved (App⊕realm) required-identity-field policy for the host the SPA was
 * loaded from. Email is always 'Required' (the anchor); the others are one of
 * 'Off' | 'Optional' | 'Required'. Drives which inputs forms render and require.
 */
export type FieldRequirement = 'Off' | 'Optional' | 'Required'

export interface RegistrationFieldsConfig {
  Email: FieldRequirement
  Username: FieldRequirement
  Firstname: FieldRequirement
  Lastname: FieldRequirement
}

export interface LegalConfig {
  TermsOfServiceUrl: string | null
  PrivacyPolicyUrl: string | null
}

/** ADR 0025 — sign-in methods of the sign-in's target app (or Modgud's own portal). */
export interface SignInConfig {
  Password: boolean
  EmailCode: boolean
  Passkey: boolean
  /** The target app's passkeys reach this page only through WebAuthn related origins. */
  PasskeyNeedsRelatedOrigins?: boolean
  MinimumLevel: 'Single' | 'Multi'
}

export interface AppConfig {
  /** The realm's declared public origin (ADR 0023) — where its login page runs. Null until loaded. */
  PublicOrigin: string | null
  SignIn: SignInConfig
  InternalLoginEnabled: boolean
  MagicLinkSelfService: boolean
  TwoFactorGracePeriodDays: number
  IsControlPlane: boolean              // true ⇔ the realm hosting this SPA is the Control Plane
  Branding: BrandingConfig
  PageTheme: PageThemeConfig | null
  Features: FeatureFlags
  RegistrationFields: RegistrationFieldsConfig
  Legal: LegalConfig
  /** Effective PageBuilder schemas for the current Host/OAuth client context. */
  Pages: Record<string, string>
}

const defaults: AppConfig = {
  PublicOrigin: null,
  SignIn: { Password: true, EmailCode: false, Passkey: true, MinimumLevel: 'Single' },
  InternalLoginEnabled: true,
  MagicLinkSelfService: true,
  TwoFactorGracePeriodDays: 14,
  IsControlPlane: false,
  Branding: {
    ProductName: null,
    LogoUrl: null,
    FaviconUrl: null,
    PrimaryColor: null,
  },
  PageTheme: null,
  Features: {
    PageBuilder: false,
    PositionTerminals: false,
  },
  // Lenient default = today's behaviour, used until /api/app-info responds.
  RegistrationFields: {
    Email: 'Required',
    Username: 'Optional',
    Firstname: 'Optional',
    Lastname: 'Optional',
  },
  Legal: {
    TermsOfServiceUrl: null,
    PrivacyPolicyUrl: null,
  },
  Pages: {},
}

/**
 * Applies non-page presentation to the document at SPA boot: document title
 * and favicon. Cocoar theme tokens deliberately do not belong on the document
 * root: an Application theme must only inherit into its selected custom page,
 * never into Modgud chrome or a built-in auth fallback.
 *
 * Logo + ProductName are read by views that render them (header / login)
 * via the store directly — DOM-side this function only handles globals.
 */
function applyBranding(branding: BrandingConfig): void {
  document.title = branding.ProductName || 'Modgud'

  let link = document.querySelector<HTMLLinkElement>('link[rel="icon"]')
  if (branding.FaviconUrl) {
    if (!link) {
      link = document.createElement('link')
      link.rel = 'icon'
      document.head.appendChild(link)
    }
    link.href = branding.FaviconUrl
  } else if (link) {
    link.href = '/favicon.ico'
  }
}

export const useAppConfigStore = defineStore('appConfig', () => {
  const http = useHttpClient('/api/app-info').withTimeout(SIGN_IN_TIMEOUT_MS)
  const config = ref<AppConfig>({ ...defaults })
  const loaded = ref(false)

  async function fetchConfig(returnUrl?: string) {
    try {
      const request = returnUrl
        ? http.setQueryParameter('returnUrl', returnUrl)
        : http
      const result = await request.get<AppConfig>()
      if (result) {
        config.value = {
          ...defaults,
          ...result,
          Branding: { ...defaults.Branding, ...(result.Branding ?? {}) },
          PageTheme: result.PageTheme ? { ...result.PageTheme } : null,
          Features: { ...defaults.Features, ...(result.Features ?? {}) },
          RegistrationFields: { ...defaults.RegistrationFields, ...(result.RegistrationFields ?? {}) },
          Legal: { ...defaults.Legal, ...(result.Legal ?? {}) },
          Pages: { ...(result.Pages ?? {}) },
        }
        applyBranding(config.value.Branding)
      }
    } catch {
      config.value = {
        ...defaults,
        Branding: { ...defaults.Branding },
        PageTheme: null,
        Features: { ...defaults.Features },
        RegistrationFields: { ...defaults.RegistrationFields },
        Legal: { ...defaults.Legal },
        Pages: {},
      }
      applyBranding(config.value.Branding)
    }
    finally { loaded.value = true }
  }

  async function load() {
    if (loaded.value) return
    await fetchConfig()
  }

  /** Refresh presentation for a local /connect/authorize continuation. */
  async function loadForLogin(returnUrl: string) {
    await fetchConfig(returnUrl)
  }

  return { config, loaded, load, loadForLogin }
})
