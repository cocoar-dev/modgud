import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import { SIGN_IN_TIMEOUT_MS, useHttpClient } from '@/composables/useHttpClient'
import { useSignalR } from '@/composables/useSignalR'
import type { AuthUser, EmailOtpStatus, LoginResponse } from '@/models/auth'

// Shape of the DataEvent the UserHub broadcasts — same wire format as
// useEntityService uses. We only need Action + Payload here; Payload items
// for "Created"/"Updated" carry UserDto (PascalCase), with Id as the first
// field we match against.
interface UserHubEvent {
  Action: 'Created' | 'Updated' | 'Deleted' | 'FullSync'
  Subject: string
  Payload: Array<{ Id?: string } | string>
}

export const useAuthStore = defineStore('auth', () => {
  const http = useHttpClient('/api/account').withTimeout(SIGN_IN_TIMEOUT_MS)
  const emailOtpHttp = useHttpClient('/api/account/email-otp').withTimeout(SIGN_IN_TIMEOUT_MS)
  const passwordlessOtpHttp = useHttpClient('/api/account/passwordless-otp').withTimeout(SIGN_IN_TIMEOUT_MS)
  const magicLinkHttp = useHttpClient('/api/account/magic-link').withTimeout(SIGN_IN_TIMEOUT_MS)
  const signalr = useSignalR()

  const user = ref<AuthUser | null>(null)
  const isAuthenticated = computed(() => user.value !== null)
  const permissions = computed(() => user.value?.Permissions ?? [])

  // Live-refresh `user` when anything updates the current user on the server
  // (admin editing profile fields, IdP user-update-script, SCIM later, …).
  // Subscribes once on first successful fetchMe. useSignalR restores the active
  // stream after reconnect. Payload.Id from the UserHub is the same ShortGuid
  // as user.Id, so a straight string-compare is enough to filter.
  let signalrSubscribed = false
  function ensureUserUpdateSubscription() {
    if (signalrSubscribed) return
    signalrSubscribed = true
    // B4-AP-06 — the self stream: only this user's own events, no user:read needed, so a
    // plain user sees an approval or an admin edit of their profile live.
    signalr.stream<UserHubEvent>('UserActions.SubscribeSelf').subscribe({
      next: (ev) => {
        if (ev.Action !== 'Updated' && ev.Action !== 'Created') return
        const myId = user.value?.Id
        if (!myId) return
        const match = ev.Payload.some(
          (p) => typeof p === 'object' && p !== null && 'Id' in p && p.Id === myId
        )
        if (match) {
          // Refetch /me rather than trying to merge UserDto → AuthUser —
          // the shapes diverge (AuthUser has Permissions, Has2FA, etc.)
          // and /me is the authoritative view.
          fetchMe()
        }
      },
      error: (err) => console.error('[auth.store] UserActions stream error:', err),
    })
  }

  /**
   * Mirrors the backend PermissionEvaluator (post-Step-4 catalog refactor).
   * Permission strings are bare 2-segment <c>"&lt;resource&gt;:&lt;action&gt;"</c>
   * (e.g. "user:read") plus the synthetic "realm:admin" entry. The App
   * context is implicit: /me returns the union of modgud and (when
   * the realm has it) control-plane grants, so all admin sidebar gates
   * and dashboard cards see a single bare-string set.
   *
   * Bypasses recognised:
   *   - realm:admin                  → realm-wide bypass
   *   - <resource>:admin             → covers every action on that resource
   *
   * Realm-management UI (control-plane resources like realm:read/write)
   * is additionally hidden on non-Control-Plane realms — the underlying
   * routing gate 404s anyway, but we hide the entries so users don't get
   * a "link worked, page is 404" experience. That extra clamp lives at
   * call sites that read the IsControlPlane flag directly.
   */
  function hasPermission(permission: string): boolean {
    const grants = permissions.value

    if (grants.includes('realm:admin')) return true
    if (grants.includes(permission)) return true

    const parts = permission.split(':')
    if (parts.length === 2) {
      if (grants.includes(`${parts[0]}:admin`)) return true
    }
    return false
  }

  /**
   * Login with username and password.
   * Returns MfaMethods if 2FA is needed, otherwise completes login.
   */
  async function login(userName: string, password: string, rememberMe: boolean = false, returnUrl?: string): Promise<LoginResponse | void> {
    const result = await http.addPath('login').post<LoginResponse>({
      UserName: userName,
      Password: password,
      RememberMe: rememberMe,
      ReturnUrl: returnUrl ?? null,
    })
    if (result?.RequiresMfa) {
      // Partial sign-in only (TwoFactorUserId cookie) — /api/account/me would 401.
      // Caller (LoginView) shows the MFA-choice/code step; fetchMe runs after mfaLogin succeeds.
      return result
    }
    if (result?.RequiresSecureSetup) {
      // Full sign-in already happened on the backend (PasswordSignInAsync.Succeeded
      // before the 2FA-setup-required gate). SecureSetupModal reads authStore.user.Email
      // for the Email-OTP option, so we MUST populate the store now — otherwise the
      // modal renders the "no email configured" branch even though one is on file.
      await fetchMe()
      return result
    }
    await fetchMe()
  }

  /**
   * Complete 2FA login with TOTP code.
   */
  async function mfaLogin(code: string, rememberMe: boolean = false): Promise<void> {
    await http.addPath('mfa', 'login').post({ Code: code, RememberMe: rememberMe })
    await fetchMe()
  }

  /**
   * Request Email OTP code (sends email). Call during 2FA flow.
   */
  async function requestEmailOtp(): Promise<void> {
    await emailOtpHttp.addPath('login', 'request').post({})
  }

  /**
   * Complete 2FA login with Email OTP code.
   */
  async function emailOtpLogin(code: string, rememberMe: boolean = false): Promise<void> {
    await emailOtpHttp.addPath('login').post({ Code: code, RememberMe: rememberMe })
    await fetchMe()
  }

  /** Request a primary-factor login code for the hosted browser flow. */
  async function requestPasswordlessOtp(email: string, returnUrl?: string): Promise<void> {
    await passwordlessOtpHttp.addPath('request').post({
      Email: email,
      ReturnUrl: returnUrl ?? null,
    })
  }

  /**
   * Redeem a primary-factor login code. ADR 0025 — when the sign-in's target app
   * (or the user's own TOTP) needs more, returns MfaMethods instead of signing in.
   */
  async function passwordlessOtpLogin(
    email: string,
    code: string,
    rememberMe: boolean = false,
    returnUrl?: string,
  ): Promise<LoginResponse | void> {
    const result = await passwordlessOtpHttp.addPath('login').post<LoginResponse>({
      Email: email,
      Code: code,
      RememberMe: rememberMe,
      ReturnUrl: returnUrl ?? null,
    })
    if (result?.RequiresMfa) return result
    await fetchMe()
    return result
  }

  /**
   * ADR 0025 — raise the current session for a pending authorization whose app needs
   * a second factor: returns the factors that can be used, or nothing left to do.
   */
  async function beginStepUp(returnUrl?: string, reauthenticate = false): Promise<LoginResponse> {
    return await http.addPath('step-up').post<LoginResponse>({
      ReturnUrl: returnUrl ?? null,
      Reauthenticate: reauthenticate,
    })
  }

  /**
   * Get Email OTP status for current user (profile page).
   */
  async function getEmailOtpStatus(): Promise<EmailOtpStatus> {
    return await emailOtpHttp.addPath('status').get<EmailOtpStatus>()
  }

  /**
   * Enable Email OTP for current user.
   */
  async function enableEmailOtp(): Promise<void> {
    await emailOtpHttp.addPath('enable').post({})
  }

  /**
   * Disable Email OTP for current user.
   */
  async function disableEmailOtp(): Promise<void> {
    await emailOtpHttp.addPath('disable').post({})
  }

  /**
   * Request a magic link email for passwordless login. `returnUrl` threads a
   * pending post-login continuation (e.g. a /connect/authorize OIDC flow)
   * through the e-mail round trip — the backend appends it to the emailed
   * /magic-login URL as ?redirect= after validating it server-side.
   */
  async function requestMagicLink(email: string, returnUrl?: string): Promise<void> {
    await magicLinkHttp.addPath('request').post({ Email: email, ReturnUrl: returnUrl ?? null })
  }

  /**
   * Complete login via magic link token. When the account has TOTP enabled the
   * backend does NOT grant a full session — it returns RequiresMfa and sets the
   * partial-2FA cookie, so the caller (MagicLoginView) must collect the TOTP
   * code and finish via mfaLogin. Magic-link is no longer a 2FA bypass.
   */
  async function magicLinkLogin(userId: string, token: string, rememberMe: boolean = false, returnUrl?: string): Promise<LoginResponse | void> {
    const result = await magicLinkHttp.addPath('login').post<LoginResponse>({ UserId: userId, Token: token, RememberMe: rememberMe, ReturnUrl: returnUrl ?? null })
    if (result?.RequiresMfa) {
      // Partial sign-in only — /api/account/me would 401 until TOTP completes.
      return result
    }
    await fetchMe()
  }

  /**
   * Logout. For OIDC sessions, `endIdpSession` controls whether the
   * IdP-side session is also ended (RP-initiated logout). SAML v1 has no
   * Single Logout surface, so those sessions always end locally in Modgud.
   *
   * Always ends with a full-page navigation rather than SPA routing — this
   * drops the SignalR singleton, clears Pinia state, and guarantees the next
   * request re-authenticates from scratch. Critical for security when
   * permissions change mid-session.
   */
  async function logout(endIdpSession: boolean = true): Promise<void> {
    const response = await http.addPath('logout').post<{ Message: string; ExternalLogoutUrl?: string | null }>({ EndIdpSession: endIdpSession })
    user.value = null
    const target = response?.ExternalLogoutUrl ?? '/logged-out'
    window.location.assign(target)
  }

  // D.roles-F05 — permissions come from /me. No server event says that a role or a group
  // assignment changed, so refresh /me when it is older than this on admin navigation and
  // when the tab becomes visible again (the server gates every request regardless).
  const ME_MAX_AGE_MS = 60_000
  let meFetchedAt = 0
  async function refreshMeIfStale(): Promise<void> {
    if (user.value && Date.now() - meFetchedAt > ME_MAX_AGE_MS) await fetchMe()
  }
  if (typeof document !== 'undefined') {
    document.addEventListener('visibilitychange', () => {
      if (document.visibilityState === 'visible') void refreshMeIfStale()
    })
  }

  async function fetchMe(): Promise<boolean> {
    try {
      user.value = await http.addPath('me').get<AuthUser>()
      meFetchedAt = Date.now()
      // Bring SignalR up *after* we know the session cookie is valid. The
      // connection hub requires auth; starting it before login just earns a
      // 401 on /negotiate and leaves the indicator stuck in red.
      signalr.connect()
      // Subscribe to live updates the first time we know who "me" is.
      ensureUserUpdateSubscription()
      return true
    } catch {
      user.value = null
      return false
    }
  }

  return {
    user,
    isAuthenticated,
    permissions,
    hasPermission,
    refreshMeIfStale,
    login,
    mfaLogin,
    requestEmailOtp,
    emailOtpLogin,
    requestPasswordlessOtp,
    passwordlessOtpLogin,
    getEmailOtpStatus,
    enableEmailOtp,
    disableEmailOtp,
    requestMagicLink,
    magicLinkLogin,
    beginStepUp,
    logout,
    fetchMe,
  }
})
