import assert from 'node:assert/strict'
import { readFileSync, readdirSync } from 'node:fs'
import { test } from 'node:test'

// A key without German text shows its English fallback. On the pages every user sees, that is a
// sentence in the wrong language (the signed-out page was one).
const german = JSON.parse(readFileSync(new URL('../public/i18n/de.json', import.meta.url), 'utf8'))
// The file nests its keys; some at its end are written flat, as `"consent.cimdWarningShort"`.
const translated = (key) => typeof (german[key] ?? key.split('.').reduce((node, part) => node?.[part], german)) === 'string'

for (const folder of ['views/auth', 'views/profile', 'components/auth']) {
  test(`every text of ${folder} has a German translation`, () => {
    const dir = new URL(`../src/${folder}/`, import.meta.url)
    const missing = readdirSync(dir).filter((file) => /\.(vue|ts)$/.test(file)).flatMap((file) =>
      [...readFileSync(new URL(file, dir), 'utf8').matchAll(/\bt\(\s*'([\w.-]+)'/g)]
        .map(([, key]) => key).filter((key) => !translated(key)).map((key) => `${file}: ${key}`))
    assert.deepEqual([...new Set(missing)], [])
  })
}
