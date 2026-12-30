import { computed } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { useHttpClient } from '@/composables/useHttpClient'

// Paths outside the SPA (served directly by the backend) — Vue Router can't navigate
// there, so we use a full-page load after successful login.
// `/connect/*` are the OpenIddict OAuth/OIDC endpoints; an inbound third-party
// client kicks the flow off there, so completing login has to send the browser
// back to /connect/authorize verbatim, not push the path through Vue Router
// (which would silently drop it as an unknown route).
const NON_SPA_PREFIXES = ['/docs/', '/docs', '/connect/', '/connect']

// The user is signed in and waits for the next page: a slow answer must not hold them here.
const DELETION_STATUS_TIMEOUT_MS = 5_000

// Open-redirect guard: a redirect target has to be a same-origin path,
// i.e. a string starting with a single '/'. Anything starting with '//',
// 'http:', 'https:', a scheme, or a backslash could send the user to an
// attacker-controlled host after a successful login.
export function isSameOriginPath(value: unknown): value is string {
  if (typeof value !== 'string') return false    // repeated ?redirect= → string[]
  if (!value.startsWith('/')) return false       // must be absolute path
  if (value.startsWith('//')) return false       // protocol-relative URL
  if (value.startsWith('/\\')) return false      // backslash-smuggling
  // Control chars (TAB/CR/LF) are stripped by the browser's URL parser, so
  // '/\t/evil.com' would collapse to '//evil.com' — reject them.
  // eslint-disable-next-line no-control-regex
  if (/[\u0000-\u001f\u007f]/.test(value)) return false
  return true
}

/**
 * Leaves the SPA for `path`, which has to pass isSameOriginPath: the page a user lands on after
 * signing in never lies on another host. The promise stays pending while the browser loads the next page,
 * so whatever waits for it (a button, a page action) stays busy and cannot send twice. It
 * resolves only when the user comes back to this page from the browser's back/forward cache.
 */
export async function leavePage(path: string): Promise<void> {
  if (!isSameOriginPath(path)) throw new Error('The next page has to be a path of this site.')
  const returned = new Promise<void>((resolve) => {
    const onPageShow = (event: PageTransitionEvent) => {
      if (!event.persisted) return
      window.removeEventListener('pageshow', onPageShow)
      resolve()
    }
    window.addEventListener('pageshow', onPageShow)
  })
  window.location.assign(`${window.location.origin}${path}`)
  await returned
}

/**
 * Shared post-login continuation. Every flow that establishes the session
 * cookie (password, TOTP, email-OTP, passkey, magic-link, external IdP, …)
 * must finish through here so a pending `?redirect=` — typically the
 * /connect/authorize continuation of a client app's OIDC flow — is honored
 * instead of stranding the user on the dashboard. Await it: it stays pending until the
 * page is left (see leavePage).
 */
export function useLoginRedirect() {
  const route = useRoute()
  const router = useRouter()
  const gdprHttp = useHttpClient('/api/auth').withTimeout(DELETION_STATUS_TIMEOUT_MS)

  // Redirect target after login. Set as ?redirect= by the router guard, the
  // cookie handler's login challenge (ReturnUrlParameter = "redirect"), or a
  // magic-link email URL. vue-router already URL-decodes query values, so the
  // raw value is used as-is; failing the same-origin guard falls back to the
  // dashboard.
  const redirectTarget = computed(() => {
    // route.query.redirect is string | string[] | undefined (a repeated param
    // yields an array); isSameOriginPath rejects any non-string, so a crafted
    // ?redirect=/a&redirect=/b falls back to '/' instead of throwing.
    const r = route.query.redirect
    return isSameOriginPath(r) ? r : '/'
  })

  async function finishLogin() {
    const target = redirectTarget.value

    // Self-service grace interstitial: a user who scheduled their own deletion
    // stays able to log in precisely so they can cancel. Divert them to the
    // interstitial (which continues to `target` on cancel/continue) before the
    // normal redirect. Admin recycle-bin users can't log in, so never land here.
    try {
      const status = await gdprHttp.addPath('deletion-status')
        .get<{ IsPending: boolean; Initiator?: string | null }>()
      if (status?.IsPending && status.Initiator === 'SelfService') {
        await router.push({ path: '/deletion-pending', query: { redirect: target } })
        return
      }
    } catch { /* status unavailable — never block the login on it */ }

    if (NON_SPA_PREFIXES.some((p) => target === p || target.startsWith(p + '/') || target.startsWith(p + '?'))) {
      await leavePage(target)
    } else {
      await router.push(target)
    }
  }

  return { redirectTarget, finishLogin }
}
