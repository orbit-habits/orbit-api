import assert from 'node:assert/strict'
import { readdirSync, readFileSync } from 'node:fs'
import { test } from 'node:test'

const [shaA, shaB] = ['a'.repeat(40), 'b'.repeat(40)]
const KINDS = [['push', 'push', '1', '1001'], ['push rerun', 'push', '2', '1002'], ['pull_request', 'pull_request', '1', '1003'], ['workflow_dispatch', 'workflow_dispatch', '1', '1004'], ['schedule', 'schedule', '1', '1005'], ['workflow_run', 'workflow_run', '1', '1006']]
const SHARED = { 'codeql.yml:push+push rerun': 'Release admission reads only test.yml and guards.yml (.github/scripts/release-admission.mjs:26), so a dropped codeql.yml rerun blocks no release.' }
const truthy = v => ![false, 0, '', null].includes(v) && !Number.isNaN(v)
const eq = (a, b) => (typeof a === typeof b ? String(a).toLowerCase() === String(b).toLowerCase() : Number(a) === Number(b))
export function evalExpr(source, ctx) {
  const t = source.match(/&&|\|\||==|!=|!|\(|\)|'[^']*'|[\w.-]+/g) ?? []
  const primary = (x = t.shift()) => (x === '!' ? !truthy(primary()) : x === '(' ? [or(), t.shift()][0] : x.startsWith("'") ? x.slice(1, -1) : x.split('.').reduce((v, k) => v?.[k] ?? null, ctx))
  const cmp = (l = primary()) => (t[0] === '==' || t[0] === '!=' ? (t.shift() === '==') === eq(l, primary()) : l)
  const fold = (fn, op, pick, v = fn()) => (t[0] === op && t.shift() ? fold(fn, op, pick, pick(v, fn())) : v)
  const or = () => fold(() => fold(cmp, '&&', (v, n) => (truthy(v) ? n : v)), '||', (v, n) => (truthy(v) ? v : n))
  return or()
}
export function parseWorkflow(text) {
  const block = key => text.match(new RegExp(`^${key}:\\n((?:  .*(?:\\n|$)|\\n)*)`, 'm'))?.[1] ?? ''
  const conc = block('concurrency')
  return { name: text.match(/^name:\s*(.+)$/m)?.[1].trim(), triggers: new Set([...block('on').matchAll(/^  ([\w-]+):/gm)].map(m => m[1])), group: conc.match(/^  group:\s*(.+)$/m)?.[1].trim(), cancel: conc.match(/^  cancel-in-progress:\s*(.+)$/m)?.[1].trim(), queue: conc.match(/^  queue:\s*(.+)$/m)?.[1].trim() }
}
const evalConc = (wf, github, inputs = { environment: 'staging' }) => ({ group: wf.group.replace(/\$\{\{\s*(.*?)\s*\}\}/g, (_, e) => String(evalExpr(e, { github, inputs }) ?? '')), cancel: wf.cancel === 'true' ? true : wf.cancel === 'false' || !wf.cancel ? false : truthy(evalExpr(wf.cancel.replace(/^\$\{\{|\}\}$/g, ''), { github, inputs })) })
const loadWorkflows = (dir = new URL('../workflows/', import.meta.url)) => readdirSync(dir).filter(f => /\.ya?ml$/.test(f)).sort().map(f => [f, parseWorkflow(readFileSync(new URL(f, dir), 'utf8'))])
export function checkConcurrency(workflows) {
  const runs = workflows.filter(([, wf]) => wf.group).map(([file, wf]) => [file, wf, KINDS.filter(([, tr]) => wf.triggers.has(tr)).map(([kind, event_name, run_attempt, run_id]) => ({ kind, ...evalConc(wf, { workflow: wf.name, event_name, ref: 'refs/heads/main', sha: shaA, run_id, run_attempt, event: event_name === 'pull_request' ? { pull_request: { number: 42 } } : {} }) }))])
  const within = runs.flatMap(([file, wf, list]) => (wf.queue === 'max' ? (list.some(r => r.cancel) ? [`${file}: queue: max cannot combine with cancel-in-progress: true`] : []) : list.flatMap((a, i) => list.slice(i + 1).filter(b => a.group === b.group && !SHARED[`${file}:${a.kind}+${b.kind}`]?.trim()).map(b => `${file}: ${a.kind} and ${b.kind} share concurrency group "${a.group}" without queue: max`))))
  const across = runs.flatMap(([fileA, wfA, listA], i) => runs.slice(i + 1).flatMap(([fileB, wfB, listB]) => (wfA.queue === 'max' && wfB.queue === 'max' ? [] : [...new Set(listA.map(r => r.group).filter(g => listB.some(r => r.group === g)))].map(g => `${fileA} and ${fileB} share concurrency group "${g}" without queue: max`))))
  return [...within, ...across]
}

test('workflows isolate concurrency groups across run kinds and files unless queue: max or SHARED allows sharing', () => {
  assert.deepEqual(checkConcurrency(loadWorkflows()), [])
  assert.deepEqual(checkConcurrency([['test.yml', parseWorkflow("name: API Tests\non:\n  workflow_dispatch:\n  pull_request:\n  push:\nconcurrency:\n  group: ${{ github.workflow }}-${{ github.event_name == 'pull_request' && github.event.pull_request.number || (github.event_name == 'workflow_dispatch' || (github.run_attempt && github.run_attempt != '1')) && github.sha || github.ref }}\n  cancel-in-progress: ${{ github.event_name == 'pull_request' }}")]]), [`test.yml: push rerun and workflow_dispatch share concurrency group "API Tests-${shaA}" without queue: max`])
  assert.deepEqual(checkConcurrency([['plan.yml', parseWorkflow('name: Plan\non:\n  schedule:\n  workflow_dispatch:\nconcurrency:\n  group: plan\n  cancel-in-progress: false')]]), ['plan.yml: workflow_dispatch and schedule share concurrency group "plan" without queue: max'])
  assert.deepEqual(checkConcurrency([['release.yml', parseWorkflow('name: Release API\non:\n  workflow_dispatch:\nconcurrency:\n  group: api-release-${{ inputs.environment }}\n  cancel-in-progress: false')], ['staging-reseed.yml', parseWorkflow('name: Staging reseed\non:\n  schedule:\nconcurrency:\n  group: api-release-staging\n  cancel-in-progress: false\n  queue: max')]]), ['release.yml and staging-reseed.yml share concurrency group "api-release-staging" without queue: max'])
})
test('main pushes share one non-cancelling group while pull requests, dispatches and push reruns keep their rules', () => {
  const pushWfs = loadWorkflows().filter(([, wf]) => wf.triggers.has('push'))
  assert.deepEqual(pushWfs.map(([f]) => f), ['codeql.yml', 'guards.yml', 'test.yml'])
  for (const [f, wf] of pushWfs) {
    const [p1, p2] = [{ sha: shaA, run_id: '1001', run_attempt: '1' }, { sha: shaB, run_id: '1002' }].map(g => evalConc(wf, { workflow: wf.name, event_name: 'push', ref: 'refs/heads/main', ...g }))
    assert.deepEqual([p1.group, p1.cancel, p2.cancel], [p2.group, false, false], f)
    const [d1, dSame, dOther, rerun] = [{ event_name: 'workflow_dispatch', sha: shaA, run_id: '2001' }, { event_name: 'workflow_dispatch', sha: shaA, run_id: '2002' }, { event_name: 'workflow_dispatch', sha: shaB, run_id: '2003' }, { event_name: 'push', sha: shaA, run_id: '1001', run_attempt: '2' }].map(g => evalConc(wf, { workflow: wf.name, ref: 'refs/heads/main', run_attempt: '1', ...g }))
    if (wf.triggers.has('workflow_dispatch')) assert.ok(d1.group !== p1.group && d1.group === dSame.group && d1.group !== dOther.group && !d1.cancel && rerun.group !== p1.group && rerun.group !== d1.group && !rerun.cancel, f)
    const [pr1, pr2, prOther] = [{ sha: shaA, run_id: '3001', n: 42 }, { sha: shaB, run_id: '3002', n: 42 }, { sha: shaB, run_id: '3003', n: 43 }].map(({ n, ...g }) => evalConc(wf, { workflow: wf.name, event_name: 'pull_request', ref: `refs/pull/${n}/merge`, event: { pull_request: { number: n } }, ...g }))
    if (wf.triggers.has('pull_request')) assert.ok(pr1.group === `${wf.name}-42` && pr1.group === pr2.group && pr1.group !== prOther.group && pr1.group !== p1.group && pr1.cancel, f)
  }
})
