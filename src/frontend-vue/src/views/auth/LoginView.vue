<script setup lang="ts">
import { ref, computed, onMounted, onErrorCaptured, provide, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { useAuthStore } from '@/stores/auth.store'
import { useAppConfigStore } from '@/stores/appconfig.store'
import AuthBrand from '@/components/auth/AuthBrand.vue'
import { useHttpClient, HttpClientError, SIGN_IN_TIMEOUT_MS } from '@/composables/useHttpClient'
import { loginErrorText } from './loginErrors'
import { usePasskeySupport } from '@/composables/usePasskeySupport'
import { leavePage, useLoginRedirect } from '@/composables/useLoginRedirect'
import { useI18n, useLocalization } from '@cocoar/vue-localization'
import {
  CoarNotice,
  CoarCard,
  CoarButton,
  CoarTextInput,
  CoarPasswordInput,
  CoarFormField,
  CoarCheckbox,
  CoarOtpInput,
} from '@cocoar/vue-ui'
import SecureSetupModal from './SecureSetupModal.vue'
import {
  normalizePageSchema,
  type ActionHandler,
  type ActionValues,
  type PageNode,
} from '@cocoar/vue-page-builder'
import {
  authPageLocale,
  createAuthPageConfig,
  createDefaultAuthPageSchema,
} from '@/page-builder/authPageConfig'
import { createAuthRuntimeContext, isPasskeyAvailable } from '@/page-builder/authPageContext'
import AuthRuntimePageRenderer from '@/page-builder/AuthRuntimePageRenderer.vue'
import { pageNodeAction } from '@/page-builder/loginPageMethods'
import {
  LOGIN_PAGE_RUNTIME_KEY,
  type ExternalLoginDto,
} from '@/page-builder/loginPageRuntime'

const { t, language } = useI18n()
const localization = useLocalization()!
const appConfig = useAppConfigStore()
const branding = computed(() => appConfig.config.Branding)

async function toggleLanguage() {
  const next = language.value === 'de' ? 'en' : 'de'
  await localization.setLanguage(next)
  localStorage.setItem('language', next)
}

const route = useRoute()
const router = useRouter()
const authStore = useAuthStore()

// Post-login continuation — reads ?redirect= (same-origin-guarded) and
// finishes every successful login through the shared redirect logic.
const { redirectTarget, finishLogin } = useLoginRedirect()

// HttpClientError.body is `unknown` by design — narrow it here. Most
// API errors are ProblemDetails-shaped, so we look for `.detail`.
function errorDetail(e: HttpClientError): string | undefined {
  const b = e.body
  if (b && typeof b === 'object' && 'detail' in b && typeof b.detail === 'string') {
    return b.detail
  }
  return undefined
}

// Form state
const userName = ref('')
const password = ref('')
const rememberMe = ref(false)
const totpCode = ref('')
const emailOtpCode = ref('')
const submitting = ref(false)
const error = ref('')

// Chrome shows saved credentials as soon as the page is there, but hands their values over
// only with the first click or key. A sign-in button disabled until then looks dead, and that
// first click on it is lost. The style below starts an animation on a filled field, which is
// the only sign of it a page gets.
const autofillPending = ref(false)
function onFieldAnimation(event: AnimationEvent) {
  if (event.animationName.startsWith('login-autofilled')) autofillPending.value = !userName.value || !password.value
}
watch([userName, password], ([name, secret]) => { if (name && secret) autofillPending.value = false })

// External auth (OIDC + SAML) — fetched anonymously, enabled providers only.
// Kind decides the entry-point URL (OIDC challenge vs SAML SP-initiated).
const externalLogins = ref<ExternalLoginDto[]>([])
async function loadExternalLogins() {
  try {
    const returnUrl = redirectTarget.value
    const res = await fetch(`/api/account/external-logins?returnUrl=${encodeURIComponent(returnUrl)}`)
    if (res.ok) externalLogins.value = await res.json()
  } catch { /* ignore — login page works without external buttons */ }
}

// Self-registration toggle — fetched anonymously. Adds a "Register"
// link to the login screen iff the realm has self-reg opted in.
const selfRegistrationEnabled = ref(false)
async function loadSelfRegistrationInfo() {
  try {
    const res = await fetch(`/api/account/self-registration-info?returnUrl=${encodeURIComponent(redirectTarget.value)}`)
    if (!res.ok) return
    const info = await res.json()
    selfRegistrationEnabled.value = !!info?.Enabled
  } catch { /* ignore — login page works without register link */ }
}
loadSelfRegistrationInfo()

function startExternalLogin(idp: ExternalLoginDto) {
  // The pending continuation rides ?redirect= (set by the cookie handler /
  // router guard) — redirectTarget already applies the same-origin guard.
  // The backend start endpoints stash it and the finish endpoints redirect
  // there after the external round trip, so a /connect/authorize target
  // resumes the client app's OIDC flow.
  const returnUrl = redirectTarget.value
  // SAML is SP-initiated via its own slug-based route; OIDC goes through the
  // challenge start endpoint keyed by provider id.
  const target = idp.Kind === 'Saml'
    ? `/saml/${encodeURIComponent(idp.Slug)}/login?returnUrl=${encodeURIComponent(returnUrl)}`
    : `/api/account/external-login/${idp.Id}/start?returnUrl=${encodeURIComponent(returnUrl)}`
  return leavePage(target)
}
provide(LOGIN_PAGE_RUNTIME_KEY, { branding, externalLogins, startExternalLogin })
loadExternalLogins()

// External IdP errors ride back on /login via ?error=<code> — the backend
// finish-endpoint redirects there when something rejects (unknown subject,
// email conflict, script failure, etc.). Translate the code into a friendly
// message and show it in the same banner as the regular form errors.
const rawError = route.query.error as string | undefined
function resolveIdpError(code: string): string {
  const app = branding.value.ProductName || 'Modgud'
  const messages: Record<string, string> = {
    'Idp.NotEnabled': t('auth.idp.notEnabled', {}, 'This identity provider is not available.'),
    'Idp.InvalidToken': t('auth.idp.invalidToken', {}, 'The identity provider did not return a valid response.'),
    'Idp.Unlinked': t('auth.idp.unlinked', {}, 'This external identity has been disconnected. Contact your administrator.'),
    'Idp.LinkedToOtherUser': t('auth.idp.linkedToOtherBranded', { app }, 'This identity is already linked to a different {app} account.'),
    'Idp.LinkRequiresRecentProof': t('auth.idp.linkRequiresRecentProof', {}, 'Please confirm your account again (sign in anew) before linking another sign-in, then try again.'),
    'Idp.LinkingDisabled': t('auth.idp.linkingDisabled', {}, 'This sign-in provider cannot be linked to an existing account.'),
    'Idp.UserMissing': t('auth.idp.userMissing', {}, 'The linked user no longer exists. Please contact your administrator.'),
    'Idp.EmailNotAllowed': t('auth.idp.emailNotAllowed', {}, 'Your email domain is not allowed for this provider.'),
    'Idp.EmailRequired': t('auth.idp.emailRequired', {}, 'The identity provider did not return an email. Cannot create a new account.'),
    'Idp.EmailConflict': t('auth.idp.emailConflictBranded', { app }, 'A {app} account with this email already exists. Please contact your administrator.'),
    'Idp.NoUserAndAutoCreateOff': t('auth.idp.noUserBranded', { app }, 'No {app} account is linked to this identity and auto-creation is disabled.'),
    'Idp.JitCreationFailed': t('auth.idp.jitFailed', {}, 'Could not create a new user account.'),
    'Idp.UserUpdateFailed': t('auth.idp.updateFailed', {}, 'Failed to update the user record from the identity provider.'),
    'oidc:Correlation failed.': t('auth.idp.correlationFailed', {}, 'Login session expired. Please try again.'),
  }
  return messages[code]
    ?? t('auth.idp.genericError', { code }, 'Login via identity provider failed ({code}).')
}

// Flow steps
const step = ref<'credentials' | 'primary-otp' | 'mfa-choice' | 'totp' | 'email-otp' | 'magic-link' | 'secure-setup'>('credentials')
const mfaMethods = ref<string[]>([])
const emailOtpSent = ref(false)
const primaryOtpEmail = ref('')
const magicLinkEmail = ref('')
const magicLinkSent = ref(false)
// The built-in page's own e-mail-code sign-in (a PageBuilder page drives the same
// `primary-otp` step through its actions instead).
const loginCodeRequested = ref(false)
const loginCode = ref('')

// ADR 0025 amendment C — the user is confirming an account change by signing in again.
const reauthenticating = ref(false)
const reauthenticateText = computed(() => t('auth.login.reauthenticate', {},
  'To confirm this change to your account, sign in once more. You will return right after.'))

// Grace period state (populated from login response when RequiresSecureSetup)
const secureSetupInGrace = ref(false)
const secureSetupDueAt = ref<string | null>(null)
const passkeyLoading = ref(false)

const isPasswordless = () => !appConfig.config.SignIn.Password
// ADR 0025 — the e-mail code is a first factor of its own where the target App offers it.
const emailCodeAvailable = computed(() => appConfig.config.InternalLoginEnabled && appConfig.config.SignIn.EmailCode)

const loginPageConfig = computed(() => createAuthPageConfig(
  'login',
  authPageLocale(language.value),
  undefined,
  appConfig.config.PageTheme,
))
const loginFallbackSchema = computed(() => createDefaultAuthPageSchema('login'))
const customLoginSchema = ref<PageNode | null>(null)
const loginPageReady = ref(false)

function schemaContains(node: PageNode, id: string): boolean {
  if (node.id === id) return true
  return 'children' in node && Array.isArray(node.children)
    ? node.children.some(child => schemaContains(child, id))
    : false
}

/**
 * Whether the document wires an element to a host action.
 *
 * Matching on the action rather than on a node id is what makes this work for a
 * realm that authored its own page: the action ids are the published contract
 * (they are allow-listed in the PageConfig and handled here), while node ids are
 * the author's to choose. Keying off `login-language-switcher` meant any page
 * that named its switcher differently got a second one drawn by the host.
 */
function schemaWiresAction(node: PageNode, action: string): boolean {
  if (pageNodeAction(node) === action) return true
  return 'children' in node && Array.isArray(node.children)
    ? node.children.some(child => schemaWiresAction(child, action))
    : false
}

// Schemas saved before the parity template still rely on the legacy fixed
// notice above the renderer for callback/host errors.
const customSchemaRendersHostError = computed(() => customLoginSchema.value
  ? schemaContains(customLoginSchema.value, 'login-context-error')
  : false)
const customSchemaRendersLanguageSwitcher = computed(() => customLoginSchema.value
  ? schemaWiresAction(customLoginSchema.value, 'auth:toggle-language')
  : false)

// A renderer regression must not take authentication down. Vue render/setup
// failures immediately unmount the custom branch and reveal the hardcoded
// LoginView. `?safemode=1` remains the manual escape hatch for visual/runtime
// regressions that do not throw an exception.
onErrorCaptured((exception, _instance, info) => {
  if (!customLoginSchema.value || !['credentials', 'primary-otp'].includes(step.value)) return
  console.error('[auth-page] Custom login failed; using fixed fallback.', exception, info)
  customLoginSchema.value = null
  return false
})

const loginViewState = computed(() => step.value === 'primary-otp'
  ? 'login-code'
  : error.value
    ? 'error'
    : submitting.value || passkeyLoading.value
    ? 'submitting'
    : step.value === 'credentials'
      ? 'credentials'
      : 'mfa-continuation')
// What this browser can do with passkeys — drives the passkey button here and the
// `auth.passkey*` values a PageBuilder page reads.
const passkeySupport = usePasskeySupport()
const passkeyAvailable = computed(() => isPasskeyAvailable(appConfig.config, passkeySupport.value))
const passkeyFirst = computed(() => mfaMethods.value.includes('passkey') && passkeySupport.value.webAuthn)

const loginRuntimeContext = computed(() => createAuthRuntimeContext({
  config: appConfig.config,
  externalProviders: externalLogins.value,
  registrationEnabled: selfRegistrationEnabled.value,
  loginEmail: primaryOtpEmail.value,
  viewState: loginViewState.value,
  feedbackMessage: error.value,
  passkeySupport: passkeySupport.value,
}))
onMounted(async () => {
  try {
    await appConfig.loadForLogin(redirectTarget.value)
    if (!appConfig.config.Features.PageBuilder || route.query.safemode === '1') return
    const stored = appConfig.config.Pages.login
    if (!stored) return
    const normalized = normalizePageSchema(JSON.parse(stored), { elements: loginPageConfig.value.elementTypes })
    customLoginSchema.value = normalized.schema
  } catch {
    // A broken or unreachable customization must never make authentication
    // unavailable. The fixed login below remains the emergency-safe fallback.
    customLoginSchema.value = null
  } finally {
    if (rawError) error.value = resolveIdpError(rawError)
    loginPageReady.value = true
    // In `finally`: the try block returns early when no custom page is configured.
    await resumeSecondFactor()
  }
})

/**
 * ADR 0025 — arriving mid-sign-in: `?mfa=` hands over a pending second step (e.g.
 * from the magic-link page); `?stepup=1` means a signed-in session is below what the
 * pending authorization's app requires, and only the missing factor is asked for.
 */
async function resumeSecondFactor() {
  const pending = typeof route.query.mfa === 'string' ? route.query.mfa : ''
  if (pending) {
    await enterSecondFactor(pending.split(',').filter(Boolean))
    return
  }
  if (route.query.stepup !== '1') return
  try {
    // `for=admin`: the block came from the realm's administration, whatever page the user
    // is on — evaluate against it (the server reads "/admin" as the administration target).
    const stepUpTarget = route.query.for === 'admin' ? '/admin' : redirectTarget.value
    const result = await authStore.beginStepUp(stepUpTarget, route.query.reauth === '1')
    if (result.RequiresMfa) await enterSecondFactor(result.MfaMethods ?? [])
    else if (result.RequiresSecureSetup) applySecureSetup(result)
    else if (result.RequiresFirstFactor) {
      // Amendment C — an account change wants a recent proof and the user has no account
      // factor: the regular sign-in below, prefilled, joins the current session.
      reauthenticating.value = true
      if (result.Email) {
        primaryOtpEmail.value = result.Email
        magicLinkEmail.value = result.Email
        if (!userName.value) userName.value = result.Email
      }
    }
    else {
      // Nothing to raise (another tab did it meanwhile): what this page knows about the
      // session is stale, and the route guard would send the user straight back here.
      await authStore.fetchMe()
      await finishLogin()
    }
  } catch {
    // No session to raise (expired, signed out elsewhere): a normal sign-in follows.
  }
}

function loginErrorMessage(e: unknown): string {
  if (e instanceof HttpClientError) {
    const text = loginErrorText(e.status, e.statusText, e.body)
    return t(text.key, text.params ?? {}, text.fallback)
  }
  return t('common.connectionError', {}, 'Connection to server failed.')
}

async function performCredentialLogin(name: string, secret: string, remember: boolean) {
  try {
    const result = await authStore.login(name.trim(), secret, remember, redirectTarget.value)
    if (result?.RequiresSecureSetup) {
      secureSetupInGrace.value = result.GracePeriod === true
      secureSetupDueAt.value = result.SecureSetupDueAt ?? null
      step.value = 'secure-setup'
    } else if (result?.RequiresMfa) {
      await enterSecondFactor(result.MfaMethods ?? [])
    } else {
      await finishLogin()
    }
  } catch (e) {
    throw new Error(loginErrorMessage(e))
  }
}

/**
 * ADR 0025 — continue with the second factor the sign-in's target requires. One entry
 * for every first factor (password, e-mail code, magic link) and for a step-up of an
 * existing session. A passkey is offered as a choice: it signs in on its own.
 */
async function enterSecondFactor(methods: string[]) {
  mfaMethods.value = methods
  if (methods.length === 1 && methods[0] === 'totp') {
    step.value = 'totp'
  } else if (methods.length === 1 && methods[0] === 'email') {
    step.value = 'email-otp'
    await sendEmailOtp()
  } else {
    step.value = 'mfa-choice'
  }
}

function applySecureSetup(result: { GracePeriod?: boolean; SecureSetupDueAt?: string | null }) {
  secureSetupInGrace.value = result.GracePeriod === true
  secureSetupDueAt.value = result.SecureSetupDueAt ?? null
  step.value = 'secure-setup'
}

async function handleLogin() {
  if (!userName.value.trim() || !password.value || submitting.value) return
  submitting.value = true
  error.value = ''

  try {
    await performCredentialLogin(userName.value, password.value, rememberMe.value)
  } catch (e) {
    error.value = e instanceof Error ? e.message : loginErrorMessage(e)
  } finally {
    submitting.value = false
  }
}

function requiredString(values: ActionValues, name: string): string {
  const value = values[name]
  if (typeof value !== 'string' || !value.trim()) {
    throw new Error(t('auth.login.missingFields', {}, 'Please complete all required fields.'))
  }
  return value
}

const customLoginActions: Record<string, ActionHandler> = {
  'auth:toggle-language': async (values) => {
    const requested = values.language
    if (requested === 'de' || requested === 'en') {
      await localization.setLanguage(requested)
      localStorage.setItem('language', requested)
      return
    }
    await toggleLanguage()
  },
  'auth:login': async (values) => {
    error.value = ''
    userName.value = requiredString(values, 'username')
    password.value = requiredString(values, 'password')
    rememberMe.value = values.rememberMe === true
    await performCredentialLogin(userName.value, password.value, rememberMe.value)
  },
  'auth:passkey': async (values) => {
    error.value = ''
    rememberMe.value = values.rememberMe === true
    await handlePasskeyLogin(true)
  },
  'auth:request-login-code': async (values) => {
    error.value = ''
    primaryOtpEmail.value = requiredString(values, 'email').trim()
    await requestLoginCode()
    step.value = 'primary-otp'
  },
  'auth:verify-login-code': async (values) => {
    error.value = ''
    const code = requiredString(values, 'otpCode').replace(/[\s-]/g, '')
    try {
      const result = await authStore.passwordlessOtpLogin(primaryOtpEmail.value, code, false, redirectTarget.value)
      if (result?.RequiresMfa) {
        // The second step renders in the fixed view (not the PageBuilder page).
        await enterSecondFactor(result.MfaMethods ?? [])
        return
      }
      if (result?.RequiresSecureSetup) {
        applySecureSetup(result)
        return
      }
      await finishLogin()
    } catch (e) {
      if (e instanceof HttpClientError) {
        throw new Error(errorDetail(e) ?? t('auth.mfa.invalidCode', {}, 'Invalid code. Please try again.'))
      }
      throw new Error(t('common.connectionError', {}, 'Connection to server failed.'))
    }
  },
  'auth:resend-login-code': async () => {
    if (!primaryOtpEmail.value) {
      step.value = 'credentials'
      return
    }
    await requestLoginCode()
  },
  'auth:back-to-email': () => {
    step.value = 'credentials'
    primaryOtpEmail.value = ''
    error.value = ''
  },
  'auth:magic-link': () => {
    if (!appConfig.config.MagicLinkSelfService) {
      throw new Error(t('auth.magicLink.notAvailable', {}, 'Magic-link login is not available.'))
    }
    step.value = 'magic-link'
  },
  'auth:forgot-password': () => router.push({ path: '/forgot-password', query: { redirect: route.query.redirect } }),
  'auth:register': () => {
    if (!selfRegistrationEnabled.value) {
      throw new Error(t('auth.registration.notAvailable', {}, 'Registration is not available.'))
    }
    return router.push({ path: '/register', query: { redirect: route.query.redirect } })
  },
  'auth:external-provider': (values) => {
    const providerId = values.providerId
    const provider = typeof providerId === 'string'
      ? externalLogins.value.find(item => item.Id === providerId)
      : undefined
    if (!provider) throw new Error(t('auth.idp.notEnabled', {}, 'This identity provider is not available.'))
    return startExternalLogin(provider)
  },
  'legal:terms': () => {
    if (appConfig.config.Legal.TermsOfServiceUrl) window.location.assign(appConfig.config.Legal.TermsOfServiceUrl)
  },
  'legal:privacy': () => {
    if (appConfig.config.Legal.PrivacyPolicyUrl) window.location.assign(appConfig.config.Legal.PrivacyPolicyUrl)
  },
}

async function chooseMfaMethod(method: string) {
  error.value = ''
  if (method === 'totp') {
    step.value = 'totp'
  } else if (method === 'email') {
    step.value = 'email-otp'
    await sendEmailOtp()
  }
}

async function sendEmailOtp() {
  error.value = ''
  emailOtpSent.value = false
  try {
    await authStore.requestEmailOtp()
    emailOtpSent.value = true
  } catch (e) {
    if (e instanceof HttpClientError) {
      error.value = errorDetail(e) ?? t('auth.mfa.sendError', {}, 'Error sending code.')
    } else {
      error.value = t('common.connectionError', {}, 'Connection to server failed.')
    }
  }
}

async function handleMfaLogin() {
  if (!totpCode.value.trim() || submitting.value) return
  submitting.value = true
  error.value = ''

  try {
    await authStore.mfaLogin(totpCode.value.replace(/[\s-]/g, ''), rememberMe.value)
    await finishLogin()
  } catch (e) {
    if (e instanceof HttpClientError) {
      error.value = t('auth.mfa.invalidCode', {}, 'Invalid code. Please try again.')
    } else {
      error.value = t('common.connectionError', {}, 'Connection to server failed.')
    }
  } finally {
    submitting.value = false
  }
}

async function handleEmailOtpLogin() {
  if (!emailOtpCode.value.trim() || submitting.value) return
  submitting.value = true
  error.value = ''

  try {
    await authStore.emailOtpLogin(emailOtpCode.value.replace(/[\s-]/g, ''), rememberMe.value)
    await finishLogin()
  } catch (e) {
    if (e instanceof HttpClientError) {
      error.value = errorDetail(e) ?? t('auth.mfa.invalidCode', {}, 'Invalid code. Please try again.')
    } else {
      error.value = t('common.connectionError', {}, 'Connection to server failed.')
    }
  } finally {
    submitting.value = false
  }
}

/** Submitting the first step: the password where one is asked, else the e-mail code. */
async function handleCredentialsSubmit() {
  if (isPasswordless() && emailCodeAvailable.value) await handleLoginCodeRequest()
  else await handleLogin()
}

function startLoginCode() {
  error.value = ''
  loginCodeRequested.value = false
  loginCode.value = ''
  if (!primaryOtpEmail.value && userName.value.includes('@')) primaryOtpEmail.value = userName.value.trim()
  step.value = 'primary-otp'
}

/** Sends the code; a failure rejects with the message to show. */
async function requestLoginCode() {
  try {
    await authStore.requestPasswordlessOtp(primaryOtpEmail.value.trim(), redirectTarget.value)
  } catch (e) {
    throw new Error(e instanceof HttpClientError
      ? errorDetail(e) ?? t('auth.loginCode.requestFailed', {}, 'The code could not be sent. Please try again.')
      : t('common.connectionError', {}, 'Connection to server failed.'))
  }
}

async function handleLoginCodeRequest() {
  if (!primaryOtpEmail.value.trim() || submitting.value) return
  submitting.value = true
  error.value = ''
  try {
    await requestLoginCode()
    loginCode.value = ''
    loginCodeRequested.value = true
    step.value = 'primary-otp'
  } catch (e) {
    error.value = e instanceof Error ? e.message : String(e)
  } finally {
    submitting.value = false
  }
}

async function handleLoginCodeLogin() {
  if (!loginCode.value.trim() || submitting.value) return
  submitting.value = true
  error.value = ''
  try {
    const result = await authStore.passwordlessOtpLogin(
      primaryOtpEmail.value.trim(), loginCode.value.replace(/[\s-]/g, ''), rememberMe.value, redirectTarget.value)
    if (result?.RequiresMfa) await enterSecondFactor(result.MfaMethods ?? [])
    else if (result?.RequiresSecureSetup) applySecureSetup(result)
    else await finishLogin()
  } catch (e) {
    // A wrong or expired code is the common case: say it in the page's language.
    error.value = e instanceof HttpClientError
      ? e.status === 400
        ? t('auth.mfa.invalidCode', {}, 'Invalid code. Please try again.')
        : errorDetail(e) ?? t('common.connectionError', {}, 'Connection to server failed.')
      : t('common.connectionError', {}, 'Connection to server failed.')
  } finally {
    submitting.value = false
  }
}

async function handleMagicLinkRequest() {
  if (!magicLinkEmail.value.trim() || submitting.value) return
  submitting.value = true
  error.value = ''

  try {
    // Pass the pending continuation along — it survives the e-mail round
    // trip as ?redirect= on the emailed /magic-login URL.
    await authStore.requestMagicLink(magicLinkEmail.value.trim(), redirectTarget.value)
    magicLinkSent.value = true
  } catch {
    error.value = t('common.connectionError', {}, 'Connection to server failed.')
  } finally {
    submitting.value = false
  }
}

function backToCredentials() {
  step.value = 'credentials'
  totpCode.value = ''
  emailOtpCode.value = ''
  emailOtpSent.value = false
  magicLinkSent.value = false
  magicLinkEmail.value = ''
  loginCodeRequested.value = false
  loginCode.value = ''
  error.value = ''
}

function backToMfaChoice() {
  step.value = 'mfa-choice'
  totpCode.value = ''
  emailOtpCode.value = ''
  emailOtpSent.value = false
  error.value = ''
}

async function onSecureSetupComplete() {
  await authStore.fetchMe()
  await finishLogin()
}

async function onSecureSetupPostpone() {
  // User is authenticated (cookie set during password login) but chose to delay 2FA setup.
  // Only offered while the grace period is still active.
  await authStore.fetchMe()
  await finishLogin()
}

async function onSecureSetupLogout() {
  await authStore.logout()
  step.value = 'credentials'
}

// ── Passkey Login ──
const passkeyHttp = useHttpClient('/api/account/passkey').withTimeout(SIGN_IN_TIMEOUT_MS)

async function handlePasskeyLogin(reportToRenderer = false) {
  passkeyLoading.value = true
  error.value = ''
  try {
    const serverOptions = await passkeyHttp.addPath('login-options').post<any>({
      ReturnUrl: redirectTarget.value,
      RelatedOrigins: passkeySupport.value.relatedOrigins,
    })

    const publicKey: PublicKeyCredentialRequestOptions = {
      challenge: base64UrlToBuffer(serverOptions.challenge),
      timeout: serverOptions.timeout,
      rpId: serverOptions.rpId,
      userVerification: serverOptions.userVerification,
      allowCredentials: (serverOptions.allowCredentials ?? []).map((c: any) => ({
        ...c,
        id: base64UrlToBuffer(c.id),
      })),
    }

    const credential = await navigator.credentials.get({ publicKey }) as PublicKeyCredential
    if (!credential) throw new Error('Cancelled')

    const response = credential.response as AuthenticatorAssertionResponse

    const assertion = {
      id: credential.id,
      rawId: bufferToBase64Url(credential.rawId),
      type: credential.type,
      response: {
        authenticatorData: bufferToBase64Url(response.authenticatorData),
        clientDataJSON: bufferToBase64Url(response.clientDataJSON),
        signature: bufferToBase64Url(response.signature),
        userHandle: response.userHandle ? bufferToBase64Url(response.userHandle) : null,
      },
    }

    await passkeyHttp
      .addPath('login')
      .setQueryParameter('rememberMe', String(rememberMe.value))
      .post(assertion)
    await authStore.fetchMe()
    await finishLogin()
  } catch (e: any) {
    if (e.name === 'NotAllowedError') {
      // User cancelled
    } else if (e instanceof HttpClientError) {
      const message = t('auth.login.passkeyFailed', {}, 'Passkey login failed.')
      if (reportToRenderer) throw new Error(message)
      error.value = message
    } else {
      const message = e.message || t('auth.login.passkeyFailed', {}, 'Passkey login failed.')
      if (reportToRenderer) throw new Error(message)
      error.value = message
    }
  } finally {
    passkeyLoading.value = false
  }
}

function base64UrlToBuffer(base64url: string): ArrayBuffer {
  const base64 = base64url.replace(/-/g, '+').replace(/_/g, '/')
  const padded = base64.padEnd(base64.length + (4 - base64.length % 4) % 4, '=')
  const binary = atob(padded)
  const bytes = new Uint8Array(binary.length)
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i)
  return bytes.buffer
}

function bufferToBase64Url(buffer: ArrayBuffer): string {
  const bytes = new Uint8Array(buffer)
  let binary = ''
  for (const byte of bytes) binary += String.fromCharCode(byte)
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')
}
</script>

<template>
  <div class="min-h-screen bg-surface-50 relative">
    <button
      v-if="!['credentials', 'primary-otp'].includes(step) || !customSchemaRendersLanguageSwitcher"
      class="absolute z-10 top-4 right-4 text-xs text-surface-400 hover:text-surface-600 transition"
      @click="toggleLanguage"
    >
      {{ language === 'de' ? 'EN' : 'DE' }}
    </button>

    <div v-if="step === 'credentials' && !loginPageReady" class="flex min-h-screen items-center justify-center text-sm text-surface-400">
      {{ t('common.loading', {}, 'Loading…') }}
    </div>

    <template v-else-if="['credentials', 'primary-otp'].includes(step) && customLoginSchema">
      <CoarNotice v-if="error && !customSchemaRendersHostError" variant="error" class="custom-login-error">{{ error }}</CoarNotice>
      <CoarNotice v-if="reauthenticating" variant="info" class="custom-login-error">{{ reauthenticateText }}</CoarNotice>
      <AuthRuntimePageRenderer
        page-id="auth-login"
        :schema="customLoginSchema"
        :config="loginPageConfig"
        :actions="customLoginActions"
        :fallback-schema="loginFallbackSchema"
        :runtime-context="loginRuntimeContext"
        :locale="authPageLocale(language)"
      />
    </template>

    <div v-else class="flex min-h-screen items-center justify-center p-4">
      <div class="w-full max-w-sm">
      <!-- Logo + Title -->
      <div class="mb-8 text-center">
        <AuthBrand spacing="compact" />
        <p class="mt-2 text-sm text-surface-500">
          <template v-if="step === 'credentials' && reauthenticating">{{ reauthenticateText }}</template>
          <template v-else-if="step === 'credentials'">{{ t('auth.login.subtitle', {}, 'Sign in to continue.') }}</template>
          <template v-else-if="step === 'mfa-choice'">{{ t('auth.mfa.chooseMethod', {}, 'Choose a verification method.') }}</template>
          <template v-else-if="step === 'totp'">{{ t('auth.mfa.totpSubtitle', {}, 'Enter the code from your authenticator app.') }}</template>
          <template v-else-if="step === 'email-otp'">{{ t('auth.mfa.emailOtpSubtitle', {}, 'Enter the code from your email.') }}</template>
          <template v-else-if="step === 'magic-link'">{{ t('auth.mfa.magicLinkSubtitle', {}, 'Receive a login link via email.') }}</template>
          <template v-else-if="step === 'primary-otp' && loginCodeRequested">{{ t('auth.loginCode.enterSubtitle', {}, 'Enter the code from your email.') }}</template>
          <template v-else-if="step === 'primary-otp'">{{ t('auth.loginCode.requestSubtitle', {}, 'We send a sign-in code to your email address.') }}</template>
          <template v-else-if="step === 'secure-setup'">{{ t('auth.secureSetup.subtitle', {}, 'Secure your account before continuing.') }}</template>
        </p>
      </div>

      <!-- Secure Setup Modal (inline, replaces login card) -->
      <SecureSetupModal
        v-if="step === 'secure-setup'"
        :in-grace="secureSetupInGrace"
        :due-at="secureSetupDueAt"
        @complete="onSecureSetupComplete"
        @postpone="onSecureSetupPostpone"
        @logout="onSecureSetupLogout"
      />

      <CoarCard v-else elevated>
        <!-- Step 1: Username + Password (or passwordless alternatives) -->
        <form
          v-if="step === 'credentials'"
          class="credentials-form space-y-4"
          @submit.prevent="handleCredentialsSubmit"
          @animationstart="onFieldAnimation"
        >
          <!-- Password login (hidden at Level 2) -->
          <template v-if="appConfig.config.InternalLoginEnabled && !isPasswordless()">
            <CoarFormField required :label="t('auth.login.username', {}, 'Username')">
              <CoarTextInput
                v-model="userName"
                :placeholder="t('auth.login.username', {}, 'Username')"
                autocomplete="username"
                required
              />
            </CoarFormField>

            <CoarFormField required :label="t('auth.login.password', {}, 'Password')">
              <CoarPasswordInput
                v-model="password"
                :placeholder="t('auth.login.password', {}, 'Password')"
                autocomplete="current-password"
                required
              />
            </CoarFormField>

            <CoarCheckbox v-model="rememberMe" :label="t('auth.login.rememberMe', {}, 'Stay signed in')" />

            <CoarNotice v-if="error" variant="error">{{ error }}</CoarNotice>

            <CoarButton
              type="submit"
              :disabled="!autofillPending && (!userName.trim() || !password)"
              :loading="submitting"
              full-width
            >
              {{ t('auth.login.submit', {}, 'Sign in') }}
            </CoarButton>
          </template>

          <!-- No password: the e-mail code is the sign-in, where the App offers it -->
          <template v-if="isPasswordless() && emailCodeAvailable">
            <CoarFormField required :label="t('auth.loginCode.emailLabel', {}, 'Email')">
              <CoarTextInput
                v-model="primaryOtpEmail"
                type="email"
                :placeholder="t('auth.magicLink.emailPlaceholder', {}, 'email@example.com')"
                autocomplete="email"
                required
              />
            </CoarFormField>
            <CoarButton type="submit" :disabled="!primaryOtpEmail.trim()" :loading="submitting" full-width>
              {{ t('auth.loginCode.send', {}, 'Send code') }}
            </CoarButton>
          </template>

          <!-- Passwordless notice (Level 2) -->
          <CoarNotice v-else-if="appConfig.config.InternalLoginEnabled && isPasswordless()" variant="info">
            {{ t('auth.login.passwordlessMode', {}, 'This application uses passwordless login.') }}
          </CoarNotice>

          <!-- EOIDC-CO-01 — an error back from an external sign-in (?error=) must show even
               when the password form is not shown at all (internal login off). -->
          <CoarNotice v-if="error && !(appConfig.config.InternalLoginEnabled && !isPasswordless())" variant="error">{{ error }}</CoarNotice>

          <!-- Divider -->
          <div class="flex items-center gap-3 text-surface-400 text-xs">
            <div class="flex-1 border-t border-surface-200"></div>
            <template v-if="appConfig.config.InternalLoginEnabled">{{ t('common.or', {}, 'or') }}</template>
            <div class="flex-1 border-t border-surface-200"></div>
          </div>

          <!-- Passkey login: only where it can work (app allows it, browser can do it) -->
          <CoarButton
            v-if="passkeyAvailable"
            type="button"
            variant="secondary"
            :loading="passkeyLoading"
            full-width
            @click="handlePasskeyLogin()"
          >
            {{ t('auth.login.passkeyLogin', {}, 'Sign in with Passkey') }}
          </CoarButton>

          <!-- With a password on the page, the e-mail code is one more way in -->
          <CoarButton
            v-if="emailCodeAvailable && !isPasswordless()"
            type="button"
            variant="secondary"
            full-width
            @click="startLoginCode"
          >
            {{ t('auth.loginCode.button', {}, 'Sign-in code via email') }}
          </CoarButton>

          <!-- Magic Link Self-Service -->
          <CoarButton
            v-if="appConfig.config.MagicLinkSelfService"
            type="button"
            variant="secondary"
            full-width
            @click="step = 'magic-link'"
          >
            {{ t('auth.login.magicLinkButton', {}, 'Login link via email') }}
          </CoarButton>

          <!-- External identity providers (OIDC + SAML) -->
          <CoarButton
            v-for="idp in externalLogins"
            :key="idp.Id"
            type="button"
            variant="secondary"
            full-width
            :style="idp.ButtonColorHex ? { borderColor: idp.ButtonColorHex, color: idp.ButtonColorHex } : {}"
            @click="startExternalLogin(idp)"
          >
            {{ t('auth.login.externalPrefix', {}, 'Sign in with') }} {{ idp.DisplayName }}
          </CoarButton>

          <!-- Detours forward ?redirect= so the pending continuation (e.g. a
               client app's /connect/authorize flow) survives the side trip. -->
          <RouterLink v-if="appConfig.config.InternalLoginEnabled && !isPasswordless()" :to="{ path: '/forgot-password', query: { redirect: route.query.redirect } }" class="block text-center text-sm text-surface-500 hover:text-surface-700 hover:underline">
            {{ t('auth.login.forgotPassword', {}, 'Forgot password?') }}
          </RouterLink>

          <RouterLink v-if="selfRegistrationEnabled" :to="{ path: '/register', query: { redirect: route.query.redirect } }"
            class="block text-center text-sm text-surface-500 hover:text-surface-700 hover:underline">
            {{ t('auth.login.registerLink', {}, 'No account yet? Register →') }}
          </RouterLink>
        </form>

        <!-- Step: e-mail code as the sign-in (the first factor) -->
        <form v-else-if="step === 'primary-otp' && !loginCodeRequested" class="space-y-4" @submit.prevent="handleLoginCodeRequest">
          <CoarFormField required :label="t('auth.loginCode.emailLabel', {}, 'Email')">
            <CoarTextInput
              v-model="primaryOtpEmail"
              type="email"
              :placeholder="t('auth.magicLink.emailPlaceholder', {}, 'email@example.com')"
              autocomplete="email"
              required
            />
          </CoarFormField>
          <CoarNotice v-if="error" variant="error">{{ error }}</CoarNotice>
          <CoarButton type="submit" :disabled="!primaryOtpEmail.trim()" :loading="submitting" full-width>
            {{ t('auth.loginCode.send', {}, 'Send code') }}
          </CoarButton>
          <div class="text-center">
            <button type="button" class="text-sm text-surface-500 hover:text-surface-700 hover:underline" @click="backToCredentials">
              {{ t('auth.mfa.backToLogin', {}, 'Back to login') }}
            </button>
          </div>
        </form>

        <form v-else-if="step === 'primary-otp'" class="space-y-4" @submit.prevent="handleLoginCodeLogin">
          <CoarNotice variant="success">
            {{ t('auth.loginCode.sent', { email: primaryOtpEmail }, 'If an account exists for {email}, a code is on its way.') }}
          </CoarNotice>
          <CoarFormField :label="t('auth.loginCode.codeLabel', {}, 'Code')">
            <CoarOtpInput v-model="loginCode" type="numeric" :length="6" auto-focus required />
          </CoarFormField>
          <CoarCheckbox v-model="rememberMe" :label="t('auth.login.rememberMe', {}, 'Stay signed in')" />
          <CoarNotice v-if="error" variant="error">{{ error }}</CoarNotice>
          <CoarButton type="submit" :disabled="!loginCode.trim()" :loading="submitting" full-width>
            {{ t('auth.login.submit', {}, 'Sign in') }}
          </CoarButton>
          <div class="flex justify-between text-sm">
            <button type="button" class="text-surface-500 hover:text-surface-700 hover:underline" @click="handleLoginCodeRequest">
              {{ t('auth.emailOtp.resendCode', {}, 'Resend code') }}
            </button>
            <button type="button" class="text-surface-500 hover:text-surface-700 hover:underline" @click="startLoginCode">
              {{ t('auth.loginCode.otherEmail', {}, 'Other email address') }}
            </button>
          </div>
        </form>

        <!-- Step: MFA Choice -->
        <div v-else-if="step === 'mfa-choice'" class="space-y-4">
          <!-- ADR 0025 amendment D — a usable passkey first: one step, multi on its own. -->
          <CoarButton v-if="passkeyFirst" full-width :loading="passkeyLoading" @click="handlePasskeyLogin()">
            {{ t('auth.mfa.passkey', {}, 'Confirm with passkey') }}
          </CoarButton>

          <CoarButton v-if="mfaMethods.includes('totp')" full-width :variant="passkeyFirst ? 'secondary' : 'primary'" @click="chooseMfaMethod('totp')">
            {{ t('auth.mfa.authenticatorApp', {}, 'Authenticator App') }}
          </CoarButton>

          <CoarButton v-if="mfaMethods.includes('email')" full-width variant="secondary" @click="chooseMfaMethod('email')">
            {{ t('auth.mfa.emailCode', {}, 'Code via Email') }}
          </CoarButton>

          <CoarNotice v-if="error" variant="error">{{ error }}</CoarNotice>

          <div class="text-center">
            <button type="button" class="text-sm text-surface-500 hover:text-surface-700 hover:underline" @click="backToCredentials">
              {{ t('auth.mfa.backToLogin', {}, 'Back to login') }}
            </button>
          </div>
        </div>

        <!-- Step: TOTP Code -->
        <form v-else-if="step === 'totp'" class="space-y-4" @submit.prevent="handleMfaLogin">
          <CoarFormField :label="t('auth.mfa.authenticatorCode', {}, 'Authenticator Code')">
            <CoarOtpInput v-model="totpCode" type="numeric" :length="6" auto-focus required />
          </CoarFormField>
          <CoarNotice v-if="error" variant="error">{{ error }}</CoarNotice>
          <CoarButton type="submit" :disabled="!totpCode.trim()" :loading="submitting" full-width>
            {{ t('common.confirm', {}, 'Confirm') }}
          </CoarButton>
          <div class="text-center">
            <button type="button" class="text-sm text-surface-500 hover:text-surface-700 hover:underline"
              @click="mfaMethods.length > 1 ? backToMfaChoice() : backToCredentials()">
              {{ mfaMethods.length > 1 ? t('auth.mfa.otherMethod', {}, 'Choose other method') : t('auth.mfa.backToLogin', {}, 'Back to login') }}
            </button>
          </div>
        </form>

        <!-- Step: Email OTP -->
        <form v-else-if="step === 'email-otp'" class="space-y-4" @submit.prevent="handleEmailOtpLogin">
          <CoarNotice v-if="emailOtpSent" variant="success">
            {{ t('auth.emailOtp.codeSent', {}, 'A code was sent to your email address.') }}
          </CoarNotice>
          <CoarFormField :label="t('auth.emailOtp.label', {}, 'Email Code')">
            <CoarOtpInput v-model="emailOtpCode" type="numeric" :length="6" auto-focus required />
          </CoarFormField>
          <CoarNotice v-if="error" variant="error">{{ error }}</CoarNotice>
          <CoarButton type="submit" :disabled="!emailOtpCode.trim()" :loading="submitting" full-width>
            {{ t('common.confirm', {}, 'Confirm') }}
          </CoarButton>
          <div class="flex justify-between text-sm">
            <button type="button" class="text-surface-500 hover:text-surface-700 hover:underline" @click="sendEmailOtp">
              {{ t('auth.emailOtp.resendCode', {}, 'Resend code') }}
            </button>
            <button type="button" class="text-surface-500 hover:text-surface-700 hover:underline"
              @click="mfaMethods.length > 1 ? backToMfaChoice() : backToCredentials()">
              {{ mfaMethods.length > 1 ? t('auth.emailOtp.otherMethod', {}, 'Other method') : t('auth.emailOtp.back', {}, 'Back') }}
            </button>
          </div>
        </form>

        <!-- Step: Magic Link -->
        <div v-else-if="step === 'magic-link'" class="space-y-4">
          <template v-if="!magicLinkSent">
            <CoarFormField :label="t('auth.magicLink.emailLabel', {}, 'Email Address')">
              <CoarTextInput v-model="magicLinkEmail" :placeholder="t('auth.magicLink.emailPlaceholder', {}, 'email@example.com')"
                type="email" required @keydown.enter="handleMagicLinkRequest" />
            </CoarFormField>
            <CoarNotice v-if="error" variant="error">{{ error }}</CoarNotice>
            <CoarButton :disabled="!magicLinkEmail.trim()" :loading="submitting" full-width @click="handleMagicLinkRequest">
              {{ t('auth.magicLink.sendLink', {}, 'Send link') }}
            </CoarButton>
          </template>
          <template v-else>
            <CoarNotice variant="success">
              {{ t('auth.magicLink.sent', {}, 'If an account exists with this email, a login link was sent. Please check your inbox.') }}
            </CoarNotice>
          </template>
          <div class="text-center">
            <button type="button" class="text-sm text-surface-500 hover:text-surface-700 hover:underline" @click="backToCredentials">
              {{ t('auth.mfa.backToLogin', {}, 'Back to login') }}
            </button>
          </div>
        </div>
      </CoarCard>
      </div>
    </div>
  </div>
</template>

<style scoped>
/* Tells onFieldAnimation that the browser filled the password. */
.credentials-form :deep(input[type='password']:autofill) {
  animation: login-autofilled 1ms;
}
@keyframes login-autofilled {
  from { outline-offset: 0; }
}

.custom-login-error {
  position: fixed;
  z-index: 5;
  top: 3.25rem;
  left: 50%;
  width: min(25rem, calc(100vw - 2rem));
  transform: translateX(-50%);
}
</style>
