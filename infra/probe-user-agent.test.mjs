import { test } from 'node:test'
import { execFileSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import assert from 'node:assert/strict'
import { Kind, parse, visit } from 'graphql'
import { graphqlFences } from './graphql-docs.mjs'

const root = fileURLToPath(new URL('../', import.meta.url))
const fixtureDir = 'infra/fixtures/probe-user-agent/'
const read = file => readFileSync(`${root}${file}`, 'utf8')
const valueToken = `(?:'[^'\\\\\\r\\n]*'|"[^"\\\\\\r\\n]*"|\`[^\`\\\\\\r\\n]*\`|\\$\\{?[A-Za-z_]\\w*\\}?|[A-Za-z0-9._$/-]+)`

function stripComments(source, file) {
  if (/\.(?:sh|ya?ml|py)$/.test(file)) {
    return source.replace(/('(?:\\.|[^'])*'|"(?:\\.|[^"])*")|#[^\r\n]*/g, (_match, quoted) => quoted ?? '')
  }
  return source.replace(
    /("(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*'|`(?:\\.|[^`\\])*`)|\/\/[^\r\n]*|\/\*[\s\S]*?\*\//g,
    (_match, quoted) => quoted ?? '',
  )
}

function excludedUserAgents(filterObject) {
  const excluded = new Set()
  function walk(node) {
    if (node.kind !== Kind.OBJECT) return
    for (const field of node.fields) {
      const name = field.name.value
      if (name === 'userAgent_neq' && field.value.kind === Kind.STRING) {
        excluded.add(field.value.value)
      } else if (name === 'userAgent_notin' && field.value.kind === Kind.LIST) {
        for (const item of field.value.values) {
          if (item.kind === Kind.STRING) excluded.add(item.value)
        }
      } else if (name === 'AND') {
        const items = field.value.kind === Kind.LIST ? field.value.values : [field.value]
        for (const item of items) walk(item)
      }
    }
  }
  walk(filterObject)
  return excluded
}

function findMeasuredPaths(filterObject, fenceLine) {
  const paths = []
  visit(filterObject, {
    ObjectField(field) {
      if (field.name.value === 'clientRequestPath' && field.value.kind === Kind.STRING) {
        paths.push({
          path: field.value.value,
          line: fenceLine + (field.loc?.startToken.line ?? 0),
        })
      }
    },
  })
  return paths
}

function holdsPathLiteral(content, file, measuredPath) {
  const text = stripComments(content, file)
  const candidates = measuredPath === '/health' ? ['/health', '/health/jobs'] : [measuredPath]
  return candidates.some(candidate => {
    const escaped = candidate.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
    const pattern = new RegExp(
      `(?:['"\`]|https?:\\/\\/[A-Za-z0-9.-]+(?::\\d+)?|\\$\\{[^}\\s]+\\}|\\$[A-Za-z_][A-Za-z0-9_]*)${escaped}(?=['"\`?#\\s);,]|$)`,
    )
    return pattern.test(text)
  })
}

function resolveToken(token, constants, isShellOrYaml) {
  const trimmed = token.trim()
  const quote = trimmed[0]
  if ((quote === "'" || quote === '"' || quote === '`') && trimmed.endsWith(quote) && trimmed.length >= 2) {
    const inner = trimmed.slice(1, -1)
    if (quote === '`') {
      const single = inner.match(/^\$\{([A-Za-z_$][\w$]*)\}$/)
      if (single) return constants.get(single[1]) ?? null
      if (/\$\{/.test(inner)) return null
    } else if (quote === '"' && isShellOrYaml) {
      const single = inner.match(/^\$\{?([A-Za-z_]\w*)\}?$/)
      if (single) return constants.get(single[1]) ?? null
      if (/[$`]/.test(inner)) return null
    }
    return inner.trim() ? inner : null
  }
  const shellVar = trimmed.match(/^\$\{?([A-Za-z_]\w*)\}?$/)
  if (shellVar) return constants.get(shellVar[1]) ?? null
  if (isShellOrYaml) return !/[$`*?[\]]/.test(trimmed) && trimmed ? trimmed : null
  if (/^[A-Za-z_$][\w$]*$/.test(trimmed)) return constants.get(trimmed) ?? null
  return null
}

function extractUserAgents(content, file) {
  const isShellOrYaml = /\.(?:sh|ya?ml)$/.test(file)
  const text = stripComments(content, file)
  const constants = new Map()

  for (const match of text.matchAll(
    /(?:^|\b)(?:export\s+)?const\s+([A-Za-z_$][\w$]*)\s*=\s*(?:'([^'\\\r\n]*)'|"([^"\\\r\n]*)"|`([^`$\\\r\n]*)`)/gm,
  )) {
    const value = match[2] ?? match[3] ?? match[4] ?? ''
    if (value.trim()) constants.set(match[1], value)
  }
  for (const match of text.matchAll(
    /^[ \t]*(?:readonly[ \t]+|export[ \t]+)?([A-Za-z_]\w*)=(?:'([^'\r\n]*)'|"([^"$`\\\r\n]*)")/gm,
  )) {
    const value = match[2] ?? match[3] ?? ''
    if (value.trim()) constants.set(match[1], value)
  }
  for (const match of text.matchAll(/^[ \t]*([A-Z_][A-Z0-9_]*):[ \t]*(?:'([^'\r\n]*)'|"([^"$`\\\r\n]*)")[ \t]*$/gm)) {
    const value = match[2] ?? match[3] ?? ''
    if (value.trim()) constants.set(match[1], value)
  }

  const found = new Set()
  const add = token => {
    const resolved = resolveToken(token, constants, isShellOrYaml)
    if (resolved) found.add(resolved)
  }

  for (const pattern of [
    new RegExp(`['"]user-agent['"]\\s*:\\s*(${valueToken})`, 'gi'),
    new RegExp(`\\.(?:set|append)\\(\\s*['"]user-agent['"]\\s*,\\s*(${valueToken})\\s*\\)`, 'gi'),
    new RegExp(`\\[\\s*['"]user-agent['"]\\s*,\\s*(${valueToken})\\s*\\]`, 'gi'),
    new RegExp(`(?:^|\\s)(?:--user-agent(?:\\s+|=)|-A\\s+)(${valueToken})`, 'g'),
    new RegExp(`['"](?:--user-agent|-A)['"]\\s*,\\s*(${valueToken})`, 'g'),
  ]) {
    for (const match of text.matchAll(pattern)) add(match[1])
  }

  for (const match of text.matchAll(
    /(?:^|[\s['"])(?:-H|--header)(?:\s+|=|['"]\s*,\s*)(?:'user-agent:\s*([^'\r\n]+)'|"user-agent:\s*([^"\r\n]+)")/gi,
  )) {
    if (match[1] !== undefined) add(`'${match[1].trim()}'`)
    else if (match[2] !== undefined) add(`"${match[2].trim()}"`)
  }

  return [...found]
}

function isProbeSourceFile(file) {
  if (!file || file.endsWith('.md') || file.endsWith('.test.mjs') || file.startsWith('infra/fixtures/')) return false
  if (file.startsWith('infra/tests/') || file.endsWith('.tftest.hcl') || /\/test[_-]/.test(file)) return false
  return !/\.(?:tf|tfvars|hcl|json)$/.test(file)
}

export function checkProbeUserAgents(docs, probes) {
  const failures = []
  const queries = []
  for (const { file, content } of docs) {
    for (const { line, source } of graphqlFences(content)) {
      let document
      try {
        document = parse(source)
      } catch (error) {
        failures.push(`${file}:${line}: ${error.message}`)
        continue
      }
      visit(document, {
        Argument(argument) {
          if (argument.name.value !== 'filter' || argument.value.kind !== Kind.OBJECT) return
          const excluded = excludedUserAgents(argument.value)
          for (const measured of findMeasuredPaths(argument.value, line)) {
            queries.push({ doc: file, line: measured.line, path: measured.path, excluded })
          }
        },
      })
    }
  }

  for (const path of new Set(queries.map(query => query.path))) {
    const matchingProbes = probes.filter(probe => holdsPathLiteral(probe.content, probe.file, path))
    for (const probe of matchingProbes) {
      const userAgents = extractUserAgents(probe.content, probe.file)
      if (userAgents.length === 0) {
        failures.push(`${probe.file} probes ${path} with no fixed user agent`)
        continue
      }
      for (const query of queries.filter(item => item.path === path)) {
        for (const ua of userAgents) {
          if (!query.excluded.has(ua)) {
            failures.push(`${query.doc}:${query.line}: counts ${path} but does not leave out the user agent "${ua}" of ${probe.file}`)
          }
        }
      }
    }
  }
  return failures
}

const fixtureEntry = name => ({ file: `${fixtureDir}${name}`, content: read(`${fixtureDir}${name}`) })

test('the recorded Cloudflare schema lists clientRequestPath, userAgent_neq and userAgent_notin', () => {
  const { datasets } = JSON.parse(read('infra/evidence/cloudflare-graphql-agent-queries.json'))
  const fields = datasets.httpRequestsAdaptiveGroups.filterFields
  for (const field of ['clientRequestPath', 'userAgent_neq', 'userAgent_notin']) {
    assert.ok(fields.includes(field), field)
  }
})

test('a query that does not leave out the fixed user agent of its probe fails with the exact line', () => {
  assert.deepEqual(checkProbeUserAgents([fixtureEntry('bad-doc.md')], [fixtureEntry('probe.txt')]), [
    'infra/fixtures/probe-user-agent/bad-doc.md:8: counts /.well-known/search but does not leave out the user agent "x-probe" of infra/fixtures/probe-user-agent/probe.txt',
  ])
})

test('a query with userAgent_neq or userAgent_notin inside AND passes, and OR does not count', () => {
  const probe = fixtureEntry('probe.txt')
  assert.deepEqual(checkProbeUserAgents([fixtureEntry('good-doc.md')], [probe]), [])
  assert.deepEqual(checkProbeUserAgents([fixtureEntry('good-notin-doc.md')], [probe]), [])
  const orDoc = {
    file: 'doc.md',
    content: read(`${fixtureDir}good-notin-doc.md`).replace('AND:', 'OR:'),
  }
  assert.deepEqual(checkProbeUserAgents([orDoc], [probe]), [
    'doc.md:8: counts /.well-known/search but does not leave out the user agent "x-probe" of infra/fixtures/probe-user-agent/probe.txt',
  ])
})

test('a probe of a measured path with no fixed user agent fails with the exact line', () => {
  assert.deepEqual(checkProbeUserAgents([fixtureEntry('good-doc.md')], [fixtureEntry('probe-no-user-agent.txt')]), [
    'infra/fixtures/probe-user-agent/probe-no-user-agent.txt probes /.well-known/search with no fixed user agent',
  ])
  const dynamicProbe = {
    file: 'infra/dynamic-probe.mjs',
    content: "await fetch('https://useorbit.org/.well-known/search', { headers: { 'user-agent': process.env.UA } })\n",
  }
  assert.deepEqual(checkProbeUserAgents([fixtureEntry('good-doc.md')], [dynamicProbe]), [
    'infra/dynamic-probe.mjs probes /.well-known/search with no fixed user agent',
  ])
})

test('a /health query also matches /health/jobs, skips unrelated health paths, and accepts curl flags', () => {
  const healthDoc = {
    file: 'infra/health.md',
    content: '```graphql\nquery Q {\n  viewer {\n    zones {\n      httpRequestsAdaptiveGroups(filter: { clientRequestPath: "/health", userAgent_notin: ["jobs-probe", "wf-probe"] }) {\n        count\n      }\n    }\n  }\n}\n```\n',
  }
  const probes = [
    { file: 'infra/workers/jobs.mjs', content: 'await fetch("https://api.useorbit.org/health/jobs", { headers: { "User-Agent": "jobs-probe" } })\n' },
    { file: '.github/workflows/health.yml', content: 'run: curl -fsS --user-agent "wf-probe" https://api.useorbit.org/health\n' },
    { file: '.github/scripts/other.mjs', content: 'await fetch("https://api.useorbit.org/health/stripe")\nawait fetch("https://orbit-web.onrender.com/api/health")\n' },
  ]
  assert.deepEqual(checkProbeUserAgents([healthDoc], probes), [])
  const shortFlagProbe = { file: '.github/scripts/ping.sh', content: "curl -fsS -A 'missing-ua' https://api.useorbit.org/health\n" }
  assert.deepEqual(checkProbeUserAgents([healthDoc], [shortFlagProbe]), [
    'infra/health.md:5: counts /health but does not leave out the user agent "missing-ua" of .github/scripts/ping.sh',
  ])
})

test('every tracked probe of a measured path sends a fixed user agent that every measurement query leaves out', () => {
  const docFiles = execFileSync('git', ['ls-files', '-z', '*.md'], { cwd: root, encoding: 'utf8' })
    .split('\0')
    .filter(file => file && !file.startsWith('infra/fixtures/'))
  const probeFiles = execFileSync('git', ['ls-files', '-z', '--', 'infra', '.github/workflows', '.github/scripts'], {
    cwd: root,
    encoding: 'utf8',
  })
    .split('\0')
    .filter(isProbeSourceFile)

  assert.ok(docFiles.includes('infra/email-and-bot-protection.md'))
  for (const expected of [
    'infra/check-agent-search.mjs',
    'infra/workers/staging-pinger.mjs',
    'infra/workers/production-health.mjs',
    '.github/workflows/production-plan.yml',
  ]) {
    assert.ok(probeFiles.includes(expected), expected)
  }

  const docs = docFiles.map(file => ({ file, content: read(file) }))
  const probes = probeFiles.map(file => ({ file, content: read(file) }))
  assert.deepEqual(checkProbeUserAgents(docs, probes), [])
})
