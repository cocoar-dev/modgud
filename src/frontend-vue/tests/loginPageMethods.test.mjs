import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import { setElementQuickProperty } from '@cocoar/vue-page-builder'
import { loginPageMissingMethods, pageNodeAction } from '../src/page-builder/loginPageMethods.ts'

const template = JSON.parse(readFileSync(new URL('../src/page-builder/documents/login.json', import.meta.url), 'utf8'))

// B10-PA02 — the shipped login template must offer every sign-in method, e-mail code included.
test('the shipped login template offers every sign-in method', () => {
  assert.deepEqual(loginPageMissingMethods(template), [])
})

test('a page without the code actions is reported as missing e-mail code', () => {
  const page = { id: 'p', type: 'page', children: [
    { id: 'a', type: 'button', props: { action: 'auth:login' } },
    { id: 'b', type: 'button', props: { action: 'auth:passkey' } },
    { id: 'c', type: 'button', props: { action: 'auth:magic-link' } },
    { id: 'd', type: 'button', props: { action: 'auth:request-login-code' } },
  ] }
  assert.deepEqual(loginPageMissingMethods(page), ['emailCode'])
})

test('an action picked in the properties panel counts and wins over props', () => {
  const inPanel = (action, props = {}) => ({
    id: action, type: 'button', props, elementCode: setElementQuickProperty(undefined, 'props.action', action),
  })
  assert.equal(pageNodeAction(inPanel('auth:login', { action: 'auth:passkey' })), 'auth:login')
  assert.equal(pageNodeAction({ id: 'x', type: 'button', props: { action: 'auth:passkey' } }), 'auth:passkey')
  assert.equal(pageNodeAction({ id: 'x', type: 'paragraph' }), undefined)
  const page = { id: 'p', type: 'page', children: [
    'auth:login', 'auth:passkey', 'auth:magic-link', 'auth:request-login-code', 'auth:verify-login-code',
  ].map((action) => inPanel(action)) }
  assert.deepEqual(loginPageMissingMethods(page), [])
})
