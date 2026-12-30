import assert from 'node:assert/strict'
import { test } from 'node:test'
import { registerHooks } from 'node:module'

registerHooks({
  resolve(specifier, context, next) {
    if (specifier === '@/composables/useHttpClient') return { url: 'data:text/javascript,export const useHttpClient=()=>({})', shortCircuit: true }
    if (specifier === 'vue-router') return { url: 'data:text/javascript,export const useRoute=()=>({}),useRouter=()=>({})', shortCircuit: true }
    return next(specifier, context)
  },
})
const { leavePage } = await import('../src/composables/useLoginRedirect.ts')

const assigned = []
globalThis.window = {
  location: { origin: 'https://id.example', assign: (url) => assigned.push(url) },
  addEventListener() {}, removeEventListener() {},
}

test('leavePage goes to a path of this site', () => {
  void leavePage('/connect/authorize?client_id=a')
  assert.deepEqual(assigned.splice(0), ['https://id.example/connect/authorize?client_id=a'])
})

test('leavePage refuses every address of another site', async () => {
  for (const url of ['https://evil.example', '//evil.example', '/\\evil.example', '/\t/evil.example', '@evil.example', '.evil.example', 'javascript:alert(1)', ''])
    await assert.rejects(leavePage(url), undefined, url)
  assert.deepEqual(assigned, [])
})
