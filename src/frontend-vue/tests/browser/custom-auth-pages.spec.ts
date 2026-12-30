import { test, expect, type Page } from '@playwright/test'
import { readFileSync } from 'node:fs'
import { extname, resolve, sep } from 'node:path'

// Sign-in and consent as Page Builder pages, with slow, failing and lost answers. Real SPA,
// views, renderer and page-code worker; only HTTP is simulated.
const origin = 'http://modgud.invalid'
const buildDir = process.env.MODGUD_BROWSER_DIST
if (!buildDir) throw new Error('Set MODGUD_BROWSER_DIST to an isolated build.')
const dist = resolve(buildDir)
const index = readFileSync(resolve(dist, 'index.html'))
const mime: Record<string, string> = {
  '.html': 'text/html', '.js': 'application/javascript', '.css': 'text/css',
  '.json': 'application/json', '.svg': 'image/svg+xml', '.png': 'image/png',
  '.ico': 'image/x-icon', '.woff': 'font/woff', '.woff2': 'font/woff2',
}
const builtIn = (slot: string) =>
  readFileSync(resolve('src/page-builder/documents', `${slot}.json`), 'utf8')

// Pages a realm saved itself: no error zone, no view states. The host has to be enough.
const savedLogin = JSON.stringify({
  id: 'p', type: 'page', schemaVersion: 6, children: [
    { id: 'u', type: 'text-input', name: 'username', props: { label: 'Username' } },
    { id: 's', type: 'password-input', name: 'password', props: { label: 'Password' } },
    { id: 'b', type: 'button', props: { label: 'Sign in', action: 'auth:login' } },
  ],
})
const savedConsent = JSON.stringify({
  id: 'p', type: 'page', schemaVersion: 6, children: [
    { id: 'h', type: 'heading', props: { text: 'Our own consent page' } },
    { id: 'd', type: 'button', props: { label: 'Deny', action: 'auth:consent-deny' } },
    { id: 'a', type: 'button', props: { label: 'Allow', action: 'auth:consent-allow' } },
  ],
})

test.setTimeout(12_000)

type Answer = { status?: number; body?: unknown; delay?: number; lost?: boolean }
const authorize = '/connect/authorize?client_id=synthetic&scope=openid'

async function open(page: Page, path: string, options: {
  pages: Record<string, string>
  emailCode?: boolean
  answers?: Record<string, Answer[]>
}) {
  const calls: string[] = []
  const answers = Object.fromEntries(Object.entries(options.answers ?? {}).map(([k, v]) => [k, [...v]]))
  let signedIn = false
  const defaults: Record<string, unknown> = {
    'GET /api/app-info': {
      SignIn: { Password: true, Passkey: false, EmailCode: options.emailCode === true, MinimumLevel: 'Single' },
      Features: { PageBuilder: true, PositionTerminals: false }, MagicLinkSelfService: false,
      Branding: { ProductName: 'Synthetic' }, Pages: options.pages,
    },
    'GET /api/account/external-logins': [],
    'GET /api/account/self-registration-info': { Enabled: false },
    'GET /api/auth/deletion-status': { IsPending: false },
    'POST /api/account/login': {},
    'POST /api/account/passwordless-otp/request': {},
    'POST /api/account/mfa/setup': { SharedKey: 'SYNTHETIC', AuthenticatorUri: 'otpauth://totp/synthetic?secret=SYNTHETIC' },
    'POST /api/account/mfa/verify': {},
    'POST /api/account/passwordless-otp/login': {},
    'GET /connect/consent': {
      Ticket: 't', ClientId: 'synthetic', ClientName: 'Synthetic App', IsDynamicallyRegistered: false,
      RequestedScopes: [{ Name: 'openid', DisplayName: 'Sign-in', Description: null, Required: true }],
    },
    'POST /connect/consent': { RedirectUrl: `${authorize}&consent_ticket=t`, ReturnsToClient: true },
  }
  await page.addInitScript(() => localStorage.setItem('language', 'en'))
  await page.context().routeWebSocket('**/*', (socket) => socket.close())
  await page.context().route('**/*', async (route) => {
    const request = route.request()
    const url = new URL(request.url())
    if (url.origin !== origin) { await route.abort(); return }
    const key = `${request.method()} ${url.pathname}`
    if (url.pathname.startsWith('/api/') || url.pathname.startsWith('/connect/')) calls.push(key)
    const answer = answers[key]?.shift()
    if (answer?.delay) await new Promise((done) => setTimeout(done, answer.delay))
    if (answer?.lost) { await route.abort('connectionfailed'); return }
    if (url.pathname === '/connect/authorize') {
      await route.fulfill({ contentType: 'text/html', body: '<p>Continuation reached</p>' }).catch(() => {}); return
    }
    if (key === 'GET /api/account/me') {
      await route.fulfill({ status: signedIn ? 200 : 401, json: signedIn ? { Id: 'u', UserName: 'u', Permissions: [] } : {} }); return
    }
    if (key in defaults) {
      const status = answer?.status ?? 200
      if (key === 'POST /api/account/login' && status === 200) signedIn = true
      await route.fulfill({ status, json: answer?.body ?? (status === 200 ? defaults[key] : {}) }).catch(() => {}); return
    }
    if (url.pathname.startsWith('/api/') || url.pathname.startsWith('/signalr/')) { await route.fulfill({ status: 403, json: {} }); return }
    const file = resolve(dist, `.${decodeURIComponent(url.pathname)}`)
    if (file.startsWith(dist + sep)) {
      try {
        await route.fulfill({ body: readFileSync(file), contentType: mime[extname(file)] ?? 'application/octet-stream' })
        return
      } catch { /* SPA history fallback */ }
    }
    await route.fulfill({ body: index, contentType: 'text/html' })
  })
  await page.goto(origin + path)
  return { count: (key: string) => calls.filter((c) => c === key).length }
}

const button = (page: Page, name: string) => page.getByRole('button', { name, exact: true })

/** Clicks every 40 ms from within the page, as an impatient user would, until the next page is there. */
async function hammer(page: Page, name: string) {
  await page.evaluate((label) => {
    setInterval(() => {
      [...document.querySelectorAll('button')].find((b) => b.textContent?.trim() === label)?.click()
    }, 40)
  }, name)
}

async function credentials(page: Page) {
  await page.getByLabel('Username').or(page.getByPlaceholder('Username')).first().fill('alice')
  await page.locator('input[type=password]').fill('synthetic')
}

const loginPath = `/login?redirect=${encodeURIComponent(authorize)}`

for (const [kind, login] of [['built-in', builtIn('login')], ['saved', savedLogin]] as const) {
  test(`${kind} login: a slow sign-in and a slow next page send one request`, async ({ page }) => {
    const app = await open(page, loginPath, {
      pages: { login },
      answers: {
        'POST /api/account/login': [{ delay: 500 }],
        'GET /api/auth/deletion-status': [{ delay: 500 }],
        'GET /connect/authorize': [{ delay: 800 }],
      },
    })
    await credentials(page)
    await button(page, 'Sign in').click()
    await hammer(page, 'Sign in')
    await expect(page.getByText('Continuation reached')).toBeVisible()
    expect(app.count('POST /api/account/login')).toBe(1)
    expect(app.count('GET /connect/authorize')).toBe(1)
  })

  test(`${kind} login: a refused sign-in says why and can be repeated`, async ({ page }) => {
    const app = await open(page, loginPath, {
      pages: { login }, answers: { 'POST /api/account/login': [{ status: 401 }, { lost: true }] },
    })
    await credentials(page)
    await button(page, 'Sign in').click()
    await expect(page.getByText('Invalid username or password.')).toBeVisible()
    await button(page, 'Sign in').click()
    await expect(page.getByText('Connection to server failed.')).toBeVisible()
    await button(page, 'Sign in').click()
    await expect(page.getByText('Continuation reached')).toBeVisible()
    expect(app.count('POST /api/account/login')).toBe(3)
  })
}

// cocoar-ui-vue #122 — a password manager fills both fields within one task: two Vue updates
// before the next timer. The page code, which unlocks the button, has to see both values.
test('built-in login: autofill unlocks the button', async ({ page }) => {
  await open(page, loginPath, { pages: { login: builtIn('login') } })
  await expect(button(page, 'Sign in')).toBeDisabled()
  await page.waitForTimeout(1_500) // The bug needs a page-code worker that is up and idle.
  const user = await page.getByRole('textbox', { name: 'Username' }).elementHandle()
  const secret = await page.locator('input[type=password]').elementHandle()
  await page.evaluate(async ([u, p]) => {
    const fill = (input: Element | null, value: string) => {
      (input as HTMLInputElement).value = value
      input!.dispatchEvent(new Event('input', { bubbles: true }))
    }
    fill(u!, 'alice')
    for (let i = 0; i < 10; i++) await Promise.resolve() // Vue runs, a timer does not.
    fill(p!, 'synthetic')
  }, [user, secret])
  await expect(button(page, 'Sign in')).toBeEnabled()
})

// Chrome shows saved credentials on load but keeps their values until the first click or key. A
// test browser saves no passwords, so the test sends the animation the browser would start.
test('fixed login: credentials the browser still holds back do not block the button', async ({ page }) => {
  const app = await open(page, loginPath, { pages: {} })
  const secret = page.locator('input[type=password]')
  await expect(button(page, 'Sign in')).toBeDisabled()
  await secret.evaluate((input) => {
    const rules = [...document.styleSheets].flatMap((sheet) => [...sheet.cssRules])
    const autofill = rules.find((rule): rule is CSSStyleRule =>
      rule instanceof CSSStyleRule && rule.selectorText.includes(':autofill') && rule.style.animationName.startsWith('login-autofilled'))
    input.dispatchEvent(new AnimationEvent('animationstart', { animationName: autofill?.style.animationName, bubbles: true }))
  })
  await expect(button(page, 'Sign in')).toBeEnabled()
  await credentials(page)
  await button(page, 'Sign in').click()
  await expect(page.getByText('Continuation reached')).toBeVisible()
  expect(app.count('POST /api/account/login')).toBe(1)
})

test('authenticator setup: a refused code clears the field, the next one submits once', async ({ page }) => {
  const app = await open(page, loginPath, {
    pages: {},
    answers: {
      'POST /api/account/login': [{ body: { RequiresSecureSetup: true } }],
      'POST /api/account/mfa/verify': [{ status: 400 }],
    },
  })
  await credentials(page)
  await button(page, 'Sign in').click()
  await page.getByText('Authenticator App').first().click()
  const digits = page.locator('input[inputmode="numeric"]')
  await digits.first().click()
  await page.keyboard.type('111111')
  await expect(page.getByText('Invalid code. Please try again.')).toBeVisible()
  await expect(digits.first()).toBeFocused()
  await expect(digits.last()).toHaveValue('')
  await page.keyboard.type('222222')
  await expect(page.getByText('Account secured!')).toBeVisible()
  expect(app.count('POST /api/account/mfa/verify')).toBe(2)
})

test('login: faulty code of one element is logged and leaves the sign-in usable', async ({ page }) => {
  const warnings: string[] = []
  page.on('console', (message) => { if (message.type() === 'warning') warnings.push(message.text()) })
  const login = JSON.parse(savedLogin)
  login.children.unshift({
    id: 'faulty', type: 'paragraph', props: { text: 'Welcome' },
    elementCode: "defineElement({\n  compute(element, page) {\n    page.fields.nothing.length\n  },\n})",
  })
  await open(page, loginPath, { pages: { login: JSON.stringify(login) } })
  await credentials(page)
  await button(page, 'Sign in').click()
  await expect(page.getByText('Continuation reached')).toBeVisible()
  expect(warnings.filter((w) => w.includes('element code of "faulty" failed to run'))).toHaveLength(1)
})

test('login: a refused e-mail code request shows a sentence, not the HTTP status', async ({ page }) => {
  await open(page, loginPath, {
    pages: { login: builtIn('login') }, emailCode: true,
    answers: { 'POST /api/account/passwordless-otp/request': [{ status: 429, body: { error: 'rate_limited' } }] },
  })
  await page.getByRole('textbox', { name: /mail/i }).fill('alice@example.test')
  await page.getByRole('button', { name: /code/i }).first().click()
  await expect(page.getByText('The code could not be sent. Please try again.').first()).toBeVisible()
  await expect(page.getByText(/HTTP 429/)).toHaveCount(0)
})

// cocoar-ui-vue #149 — the page's only error zone sits in the step that is no longer visible.
const codeLoginHiddenZone = JSON.stringify({
  id: 'p', type: 'page', schemaVersion: 6, children: [
    { id: 'first', type: 'stack', props: {},
      visibleWhen: { source: 'context', path: 'runtime.viewState', operator: 'notEquals', value: 'login-code' }, children: [
        { id: 'm', type: 'text-input', name: 'email', props: { label: 'E-mail' } },
        { id: 'e', type: 'feedback', props: { kind: 'form-error' } },
        { id: 'r', type: 'button', props: { label: 'Send code', action: 'auth:request-login-code' } },
      ] },
    { id: 'second', type: 'stack', props: {},
      visibleWhen: { source: 'context', path: 'runtime.viewState', operator: 'equals', value: 'login-code' }, children: [
        { id: 'o', type: 'otp-input', name: 'otpCode', props: { label: 'Code', length: 6 } },
        { id: 'v', type: 'button', props: { label: 'Check code', action: 'auth:verify-login-code' } },
      ] },
  ],
})
for (const [kind, login] of [['built-in', builtIn('login')], ['hidden error zone', codeLoginHiddenZone]] as const) {
  test(`${kind} login: a wrong e-mail code says so once and can be repeated`, async ({ page }) => {
    const app = await open(page, loginPath, {
      pages: { login }, emailCode: true,
      answers: { 'POST /api/account/passwordless-otp/login': [{ status: 400 }] },
    })
    await page.getByRole('textbox', { name: /mail/i }).fill('alice@example.test')
    await page.getByRole('button', { name: /code/i }).first().click()
    await page.locator('input[autocomplete="one-time-code"], input[inputmode="numeric"]').first().click()
    await page.keyboard.type('000000')
    const confirm = page.getByRole('button', { name: /^(check code|sign in)$/i }).last()
    await confirm.click()
    await expect(page.getByText('Invalid code. Please try again.').filter({ visible: true })).toHaveCount(1)
    await confirm.click()
    await expect(page.getByText('Continuation reached')).toBeVisible()
    expect(app.count('POST /api/account/passwordless-otp/login')).toBe(2)
  })
}

for (const [kind, consent] of [['built-in', builtIn('consent')], ['saved', savedConsent]] as const) {
  test(`${kind} consent: a failed decision says so and can be repeated`, async ({ page }) => {
    const app = await open(page, '/consent?ticket=t', {
      pages: { consent }, answers: { 'POST /connect/consent': [{ status: 500 }, { lost: true }] },
    })
    await button(page, 'Allow').click()
    await expect(page.getByText('Could not submit your decision. Please try again.')).toBeVisible()
    await button(page, 'Allow').click()
    await expect(page.getByText('Connection to server failed.')).toBeVisible()
    await button(page, 'Allow').click()
    await expect(page.getByText('Continuation reached')).toBeVisible()
    expect(app.count('POST /connect/consent')).toBe(3)
  })

  for (const decision of ['Allow', 'Deny']) {
    test(`${kind} consent: ${decision} with a slow next page sends one request`, async ({ page }) => {
      const app = await open(page, '/consent?ticket=t', {
        pages: { consent },
        answers: { 'POST /connect/consent': [{ delay: 300 }], 'GET /connect/authorize': [{ delay: 900 }] },
      })
      await button(page, decision).click()
      await hammer(page, decision)
      await expect(page.getByText('Continuation reached')).toBeVisible()
      expect(app.count('POST /connect/consent')).toBe(1)
    })
  }

  test(`${kind} consent: a request that cannot be loaded offers no decision`, async ({ page }) => {
    await open(page, '/consent?ticket=t', { pages: { consent }, answers: { 'GET /connect/consent': [{ status: 500 }] } })
    await expect(page.getByText('Failed to load the consent request.')).toBeVisible()
    await expect(button(page, 'Allow')).toHaveCount(0)
    await expect(button(page, 'Deny')).toHaveCount(0)
  })
}
