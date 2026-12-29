import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'

// The package ships the list of every text it can show. An update that adds, renames or drops
// one has to reach de.json, or the page editor turns partly English without anyone noticing.
const list = readFileSync(new URL(
  '../node_modules/@cocoar/vue-ui/skills/cocoar-vue-ui/references/components/page-builder/translation-keys.md',
  import.meta.url), 'utf8')
const english = Object.fromEntries(
  [...list.matchAll(/^\|\s*`coar\.pageBuilder\.([^`]+)`\s*\|\s*(.+?)\s*\|\s*$/gm)].map(([, key, text]) => [key, text]))

const flatten = (node, path = '') => Object.entries(node).flatMap(([key, value]) =>
  typeof value === 'string' ? [[path + key, value]] : flatten(value, `${path}${key}.`))
const german = Object.fromEntries(flatten(
  JSON.parse(readFileSync(new URL('../public/i18n/de.json', import.meta.url), 'utf8')).coar.pageBuilder))

test('the German Page Builder texts match the keys of the installed package', () => {
  assert.ok(Object.keys(english).length > 100, 'the key list could not be read')
  assert.deepEqual(Object.keys(german).sort(), Object.keys(english).sort())
})

test('the German Page Builder texts keep the placeholders', () => {
  const placeholders = (text) => [...text.matchAll(/\{\w+\}/g)].map(([name]) => name).sort()
  for (const [key, text] of Object.entries(german)) assert.deepEqual(placeholders(text), placeholders(english[key]), key)
})
