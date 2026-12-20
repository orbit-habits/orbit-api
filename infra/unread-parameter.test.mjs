import { test } from 'node:test'
import { execFileSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'
import assert from 'node:assert/strict'
import { findUnreadParameters } from './unread-parameter.mjs'

const root = new URL('../', import.meta.url)
const fixtures = 'infra/fixtures/unread-parameter/'
const scan = file => findUnreadParameters(root, [`${fixtures}${file}`])

test('no JavaScript file of the repository keeps an unread parameter', t => {
  const files = execFileSync('git', ['ls-files', '-z', '*.mjs', '*.js', '*.cjs'], { cwd: fileURLToPath(root), encoding: 'utf8' })
    .split('\0')
    .filter(file => file && !file.startsWith('infra/fixtures/'))
  for (const file of files) t.diagnostic(`read ${file}`)
  assert.ok(files.includes('infra/probe-user-agent.test.mjs'))
  assert.ok(files.includes('infra/unread-parameter.mjs'))
  assert.ok(files.includes('tools/__tests__/release-promotion.test.mjs'))
  assert.deepEqual(findUnreadParameters(root, files), [])
})

test('the fixture copy of the orbit-api#1318 instance reports _t', () => {
  assert.deepEqual(scan('instance.fixture.mjs'), [
    `${fixtures}instance.fixture.mjs:1: parameter _t is never read`,
  ])
})

test('each planted defect fails even under an eslint-disable comment', () => {
  const file = `${fixtures}defects.fixture.mjs`
  assert.deepEqual(scan('defects.fixture.mjs'), [
    `${file}:1: '/* eslint-disable local/unread-parameter */' has no effect because you have 'noInlineConfig' setting in your config.`,
    `${file}:2: parameter _x is never read`,
    `${file}:3: parameter _ is never read`,
    `${file}:4: parameter _y is never read`,
    `${file}:5: parameter q is never read`,
    `${file}:6: parameter _ is never read`,
  ])
})

test('positional _ callbacks before a read parameter and object rest omission pass', () => {
  assert.deepEqual(scan('legal.fixture.mjs'), [])
})

test('a parse error is reported so the repository scan fails on invalid syntax', () => {
  assert.match(scan('invalid.fixture.mjs')[0], /^infra\/fixtures\/unread-parameter\/invalid\.fixture\.mjs:1: Parsing error:/)
})
