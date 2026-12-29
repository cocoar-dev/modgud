import { test, expect, request as pwRequest, type APIRequestContext, type Page } from '@playwright/test'
import { createHash, randomBytes } from 'node:crypto'
import { uniqueSuffix } from './helpers'

/**
 * ADR 0027 — an app that admits only assigned users. A user who is not assigned signs in
 * from the app and is stopped by Modgud: they can go on with another account, or return
 * to the app, which then receives `access_denied`.
 */

const ADMIN_USER = process.env.E2E_ADMIN_USER ?? 'admin'
const ADMIN_PASSWORD = process.env.E2E_ADMIN_PASSWORD ?? 'ABC12abc!'
const TEST_PASSWORD = 'TestPass1234!'

const SUFFIX = uniqueSuffix()
const APP = `pw-closed-${SUFFIX}`
const MEMBER = `pw-member-${SUFFIX}`
const OUTSIDER = `pw-outsider-${SUFFIX}`
// Nothing listens there; the tests capture the issued request.
const REDIRECT_URI = 'http://localhost/pw-access-cb'

async function post(api: APIRequestContext, path: string, data: unknown) {
  const res = await api.post(path, { data })
  if (!res.ok()) throw new Error(`POST ${path}: ${res.status()} ${await res.text()}`)
  return await res.json()
}

async function createUser(api: APIRequestContext, userName: string): Promise<string> {
  const { Id } = await post(api, '/api/user', {
    Firstname: 'PW', Lastname: 'Access', Acronym: userName, UserName: userName, Email: `${userName}@modgud.test`,
  })
  const res = await api.put(`/api/user/${Id}/password`, { data: { Password: TEST_PASSWORD } })
  if (!res.ok()) throw new Error(`set-password: ${res.status()} ${await res.text()}`)
  return Id
}

test.beforeAll(async ({ baseURL }) => {
  const admin = await pwRequest.newContext({ baseURL })
  await post(admin, '/api/account/login', { UserName: ADMIN_USER, Password: ADMIN_PASSWORD, RememberMe: false })
  const app = await post(admin, '/api/app', {
    Slug: APP, DisplayName: APP, Permissions: [], Settings: { Access: { RequireAssignment: true } },
  })
  await post(admin, '/api/admin/oauth/clients', {
    ClientId: APP, DisplayName: APP, ClientType: 'public', ConsentType: 'implicit', RequireClientSecret: false,
    RedirectUris: [REDIRECT_URI], Scopes: ['openid'], AllowedGrantTypes: ['authorization_code'], AppIds: [app.Id],
  })
  await createUser(admin, OUTSIDER)
  await post(admin, '/api/group', {
    Name: APP, MemberIds: [await createUser(admin, MEMBER)], RoleIds: [],
    MembershipMode: 'Manual', EmailMode: 'Shared', BoundTo: [APP],
  })
  await admin.dispose()
})

function authorizeUrl(): string {
  const challenge = createHash('sha256').update(randomBytes(32).toString('hex'), 'ascii').digest('base64url')
  return `/connect/authorize?${new URLSearchParams({
    response_type: 'code', client_id: APP, redirect_uri: REDIRECT_URI, scope: 'openid', state: 's1',
    code_challenge: challenge, code_challenge_method: 'S256',
  })}`
}

async function signIn(page: Page, userName: string) {
  await page.getByRole('textbox', { name: /benutzername|username/i }).fill(userName)
  await page.getByRole('textbox', { name: /passwort|password/i }).fill(TEST_PASSWORD)
  await page.getByRole('button', { name: /anmelden|sign in|login/i }).first().click()
}

const callback = (page: Page) =>
  page.waitForRequest((r) => r.url().startsWith(REDIRECT_URI)).then((r) => new URL(r.url()).searchParams)

test.beforeEach(async ({ page }) => {
  await page.goto(authorizeUrl())
  await signIn(page, OUTSIDER)
  await page.waitForURL(/\/access-denied\?redirect=/, { timeout: 15_000 })
  await expect(page.getByRole('heading', { name: /kein zugriff|no access/i })).toBeVisible()
  await expect(page.getByText(OUTSIDER)).toBeVisible()
})

test('returning to the app hands it access_denied and keeps the Modgud session', async ({ page }, testInfo) => {
  await page.screenshot({ path: testInfo.outputPath('access-denied.png'), fullPage: true })
  const answer = callback(page)
  await page.getByRole('button', { name: /zurück zur app|back to the app/i }).click()
  const params = await answer
  expect(params.get('error')).toBe('access_denied')
  expect(params.get('state')).toBe('s1')
  expect((await page.request.get('/api/account/me')).status()).toBe(200)
})

test('another account that is assigned continues into the app', async ({ page }) => {
  await page.getByRole('button', { name: /anderes konto|another account/i }).click()
  await page.waitForURL(/\/login\?redirect=/)
  const answer = callback(page)
  await signIn(page, MEMBER)
  const params = await answer
  expect(params.get('code')).toBeTruthy()
  expect(params.get('state')).toBe('s1')
})
