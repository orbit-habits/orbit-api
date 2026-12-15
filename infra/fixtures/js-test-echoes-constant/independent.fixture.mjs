import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { failuresOf, headersOf, userAgent } from './constants.fixture.mjs'

const doc = readFileSync(new URL('./doc.md', import.meta.url), 'utf8')
assert.ok(doc.includes(`userAgent_neq: "${userAgent}"`))
assert.equal(failuresOf({ status: 500 }).length, 1)
assert.deepEqual(headersOf('a'), { 'user-agent': 'a' })
