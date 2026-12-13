import { test } from 'node:test'
import { execFileSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'
import assert from 'node:assert/strict'
import { findConstantEchoes } from './js-test-echoes-constant.mjs'

const root = new URL('../', import.meta.url)
const fixtures = 'infra/fixtures/js-test-echoes-constant/'
const scan = file => findConstantEchoes(root, [`${fixtures}${file}`])
const advice = 'take the expected value from the ticket, a recorded response or a file that the test loads'

test('no test file of the repository echoes an exported constant', t => {
  const files = execFileSync('git', ['ls-files', '-z', '*.test.mjs', '*.test.js'], { cwd: fileURLToPath(root), encoding: 'utf8' })
    .split('\0')
    .filter(file => file && !file.startsWith('infra/fixtures/'))
  for (const file of files) t.diagnostic(`read ${file}`)
  assert.ok(files.includes('infra/check-agent-search.test.mjs'))
  assert.ok(files.includes('tools/__tests__/release-smoke.test.mjs'))
  assert.deepEqual(findConstantEchoes(root, files), [])
})

test('a constant asserted equal to a literal fails, with assert and with expect', () => {
  const file = `${fixtures}literal.fixture.mjs`
  assert.deepEqual(scan('literal.fixture.mjs'), [
    `${file}:4: assert.equal(userAgent, 'orbit-agent-search-check') echoes the exported constant userAgent; ${advice}`,
    `${file}:5: expect(userAgent) echoes the exported constant userAgent; ${advice}`,
  ])
})

test('an expected value computed from the constant fails', () => {
  const file = `${fixtures}computed.fixture.mjs`
  assert.deepEqual(scan('computed.fixture.mjs'), [
    `${file}:5: assert.deepEqual(requested, endpoints.map(path => \`https://api.useorbit.org\${path}\`)) echoes the exported constant endpoints; ${advice}`,
    `${file}:6: assert.deepEqual(seen, [userAgent, userAgent]) echoes the exported constant userAgent; ${advice}`,
    `${file}:7: assert.equal(header, userAgent + '/1') echoes the exported constant userAgent; ${advice}`,
  ])
})

test('a value from a loaded file passes, and so does a call of an exported function', () => {
  assert.deepEqual(scan('independent.fixture.mjs'), [])
})
