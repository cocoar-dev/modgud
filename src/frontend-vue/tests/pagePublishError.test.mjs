import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import { pagePublishErrorText } from '../src/page-builder/pagePublishError.ts'

const read = (path) => readFileSync(new URL(path, import.meta.url), 'utf8')
const de = JSON.parse(read('../public/i18n/de.json'))
const fill = (text, params) => text.replace(/\{(\w+)\}/g, (_, name) => params[name])
const german = (key, params, fallback) =>
  fill(key.split('.').reduce((node, part) => node?.[part], de) ?? fallback, params)
const english = (_key, params, fallback) => fill(fallback, params)

const missingSource = {
  Code: 'Page.RepeatSourceMissing', Message: "Node 'e7cc6155-0ea5-446d-9971-a82f4d0f4d7a' has no repeat source.",
  ElementId: 'e7cc6155-0ea5-446d-9971-a82f4d0f4d7a', ElementName: 'anbieter', ElementType: 'repeat',
}

test('a refusal names the element as the editor does, in the language of the author', () => {
  assert.equal(pagePublishErrorText(missingSource, german), '„anbieter“ (Wiederholung) braucht eine Datenquelle.')
  assert.equal(pagePublishErrorText(missingSource, english), '"anbieter" (repeat) needs a data source.')
})

test('an internal ID is never shown, a readable one is', () => {
  assert.equal(pagePublishErrorText({ ...missingSource, ElementName: null }, german), 'Wiederholung braucht eine Datenquelle.')
  assert.equal(
    pagePublishErrorText({ Code: 'Page.ElementType', ElementId: 'login-providers', ElementType: 'login-providers' }, german),
    '„login-providers“ ist auf dieser Seite nicht erlaubt. Bitte entfernen oder ersetzen.')
})

test('a reason without a text of ours keeps the server text', () => {
  assert.match(pagePublishErrorText({ Code: 'Page.Malformed', Message: 'Every node must be an object.' }, german), /: Every node must be an object\.$/)
  assert.equal(pagePublishErrorText({ Message: 'Invalid slug.' }, german), 'Invalid slug.')
})

test('every reason of the server has a German text, or is meant to show the server text', () => {
  const codes = ['PageDocumentValidator.cs', 'PageCompositionDocumentService.cs'].flatMap((file) =>
    [...read(`../../dotnet/Modgud.Api/Features/Admin/${file}`).matchAll(/"Page\.(\w+)"/g)].map(([, code]) => code))
  const shown = ['Malformed', 'Slot', 'CompositionInvalid', 'CompositionReference']
  const { named: _n, namedType: _t, other: _o, ...texts } = de.admin.customization.pages.refused
  assert.deepEqual(Object.keys(texts).sort(), [...new Set(codes)].filter((code) => !shown.includes(code)).sort())
})
