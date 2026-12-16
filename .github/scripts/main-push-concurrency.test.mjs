import assert from 'node:assert/strict'
import { readdirSync, readFileSync } from 'node:fs'
import { test } from 'node:test'

const workflowsUrl = new URL('../workflows/', import.meta.url)
const truthy = v => ![false, 0, '', null].includes(v) && !Number.isNaN(v)
const num = v => (v === null || v === '' ? 0 : typeof v === 'boolean' ? Number(v) : Number(v))
const eq = (a, b) => (typeof a === typeof b ? String(a).toLowerCase() === String(b).toLowerCase() : num(a) === num(b))
function evalExpr(source, ctx) {
  const t = source.match(/&&|\|\||==|!=|!|\(|\)|'[^']*'|[\w.-]+/g) ?? []
  const primary = () => { const x = t.shift(); return x === '!' ? !truthy(primary()) : x === '(' ? [or(), t.shift()][0] : x.startsWith("'") ? x.slice(1, -1) : x.split('.').reduce((v, k) => v?.[k] ?? null, ctx) }
  const cmp = () => { const l = primary(); return t[0] === '==' || t[0] === '!=' ? (t.shift() === '==') === eq(l, primary()) : l }
  const and = () => { let v = cmp(); while (t[0] === '&&') { t.shift(); const n = cmp(); v = truthy(v) ? n : v } return v }
  const or = () => { let v = and(); while (t[0] === '||') { t.shift(); const n = and(); v = truthy(v) ? v : n } return v }
  return or()
}
function parseWorkflow(text) {
  const block = key => text.match(new RegExp(`^${key}:\\n((?:  .*\\n)*)`, 'm'))?.[1] ?? '', conc = block('concurrency')
  return { name: text.match(/^name:\s*(.+)$/m)?.[1].trim(), triggers: new Set([...block('on').matchAll(/^  ([\w-]+):/gm)].map(m => m[1])), group: conc.match(/^  group:\s*(.+)$/m)?.[1].trim(), cancel: conc.match(/^  cancel-in-progress:\s*(.+)$/m)?.[1].trim() }
}
const evalConc = (wf, github) => ({ group: wf.group.replace(/\$\{\{\s*(.*?)\s*\}\}/g, (_, e) => String(evalExpr(e, { github }) ?? '')), cancel: wf.cancel === 'true' ? true : wf.cancel === 'false' ? false : truthy(evalExpr(wf.cancel.replace(/^\$\{\{|\}\}$/g, ''), { github })) })

test('main pushes share one non-cancelling group while dispatch, push reruns, pull_request and schedule stay isolated', () => {
  const pushWfs = readdirSync(workflowsUrl).filter(f => /\.ya?ml$/.test(f)).sort().map(f => [f, parseWorkflow(readFileSync(new URL(f, workflowsUrl), 'utf8'))]).filter(([, wf]) => wf.triggers.has('push'))
  assert.deepEqual(pushWfs.map(([f]) => f), ['codeql.yml', 'guards.yml', 'test.yml'])
  const [shaA, shaB] = ['a'.repeat(40), 'b'.repeat(40)]
  for (const [f, wf] of pushWfs) {
    const [p1, p2] = [{ sha: shaA, run_id: '1001', run_attempt: '1' }, { sha: shaB, run_id: '1002' }].map(g => evalConc(wf, { workflow: wf.name, event_name: 'push', ref: 'refs/heads/main', ...g }))
    assert.deepEqual([p1.group, p1.cancel, p2.cancel], [p2.group, false, false], f)
    if (wf.triggers.has('workflow_dispatch')) { const [d1, dSame, dOther, rerun] = [{ event_name: 'workflow_dispatch', sha: shaA, run_id: '2001' }, { event_name: 'workflow_dispatch', sha: shaA, run_id: '2002' }, { event_name: 'workflow_dispatch', sha: shaB, run_id: '2003' }, { event_name: 'push', sha: shaA, run_id: '1001', run_attempt: '2' }].map(g => evalConc(wf, { workflow: wf.name, ref: 'refs/heads/main', run_attempt: '1', ...g })); assert.ok(d1.group !== p1.group && d1.group === dSame.group && d1.group !== dOther.group && !d1.cancel && rerun.group !== p1.group && rerun.group !== d1.group && !rerun.cancel, f) }
    if (wf.triggers.has('pull_request')) { const [pr1, pr2, prOther] = [{ sha: shaA, run_id: '3001', n: 42 }, { sha: shaB, run_id: '3002', n: 42 }, { sha: shaB, run_id: '3003', n: 43 }].map(({ n, ...g }) => evalConc(wf, { workflow: wf.name, event_name: 'pull_request', ref: `refs/pull/${n}/merge`, event: { pull_request: { number: n } }, ...g })); assert.ok(pr1.group === `${wf.name}-42` && pr1.group === pr2.group && pr1.group !== prOther.group && pr1.group !== p1.group && pr1.cancel, f) }
    if (wf.triggers.has('schedule')) assert.ok(evalConc(wf, { workflow: wf.name, event_name: 'schedule', ref: 'refs/heads/main', sha: shaA, run_id: '4001', run_attempt: '1' }).group !== p1.group, f)
  }
})
