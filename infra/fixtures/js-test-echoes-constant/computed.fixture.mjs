import assert from 'node:assert/strict'
import { endpoints, userAgent } from './constants.fixture.mjs'

export function check(requested, seen, header) {
  assert.deepEqual(requested, endpoints.map(path => `https://api.useorbit.org${path}`))
  assert.deepEqual(seen, [userAgent, userAgent])
  assert.equal(header, userAgent + '/1')
}
