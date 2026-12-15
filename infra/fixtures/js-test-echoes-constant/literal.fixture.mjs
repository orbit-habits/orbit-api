import assert from 'node:assert/strict'
import { userAgent } from './constants.fixture.mjs'

assert.equal(userAgent, 'orbit-agent-search-check')
expect(userAgent).toBe('orbit-agent-search-check')
