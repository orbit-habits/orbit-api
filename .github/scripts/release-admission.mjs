import { execFileSync } from 'node:child_process'
import { appendFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

export function requireReason(force, reason) {
  if (force && !reason?.trim()) throw new Error('force_unstaged requires a non-empty override_reason')
}
// One active and one queued push run share the main concurrency group, and a cancelled run reruns once under its SHA.
// Precedent: https://github.com/lewagon/wait-on-check-action polls the Checks API until the checks end.
export const CI_WAIT_INTERVAL_MS = 30_000
export const CI_WAIT_LIMIT_MS = 55 * 60_000

async function findCI(api, repo, sha, workflow, branch) {
  let pending = false, failed = false, cancelled
  for (let page = 1; ; page++) {
    const { workflow_runs: runs = [] } = await api(`repos/${repo}/actions/workflows/${workflow}/runs?head_sha=${sha}&branch=${encodeURIComponent(branch)}&per_page=100&page=${page}`)
    const qualifying = runs.filter(item => item.head_sha === sha && item.head_branch === branch && ['push', 'workflow_dispatch'].includes(item.event))
    const run = qualifying.find(item => item.status === 'completed' && item.conclusion === 'success')
    if (run) return { run, pending }
    for (const item of qualifying) if (item.status !== 'completed') pending = true; else if (item.conclusion === 'cancelled') cancelled ??= item; else failed = true
    if (runs.length < 100) return { run: undefined, pending, cancelled: !pending && !failed ? cancelled : undefined }
  }
}
export async function requireCI(api, repo, sha, { pause = ms => new Promise(done => setTimeout(done, ms)), intervalMs = CI_WAIT_INTERVAL_MS, limitMs = CI_WAIT_LIMIT_MS, branch = 'main' } = {}) {
  for (const workflow of ['test.yml', 'guards.yml']) {
    let reran = false
    const poll = async () => { const next = await findCI(api, repo, sha, workflow, branch); if (!next.run && !next.pending && next.cancelled?.id && !reran) { reran = true; await api(`repos/${repo}/actions/runs/${next.cancelled.id}/rerun`, 'POST'); return { pending: true } } return next }
    let found = await poll()
    for (let waited = 0; !found.run && found.pending && waited < limitMs; waited += intervalMs) {
      await pause(intervalMs)
      found = await poll()
    }
    const { run, pending } = found
    if (!run) throw new Error(`Release requires successful ${workflow === 'test.yml' ? 'API Tests' : 'Guards'} (${workflow}) on ${sha}; dispatch test.yml and guards.yml on ${branch} at that commit, then rerun the release${pending ? ` (a run was still in progress after ${limitMs / 60_000} minutes)` : ''}`)
    const checks = await api(`repos/${repo}/check-suites/${run.check_suite_id}/check-runs?per_page=100`)
    if (!checks.check_runs?.some(check => check.head_sha === sha && check.status === 'completed' && check.conclusion === 'success')) throw new Error(`No successful check runs for ${workflow} on ${sha}`)
  }
}
export async function requireSmoke(api, repo, sha, force, reason) {
  requireReason(force, reason)
  if (force) return
  for (let page = 1; ; page++) {
    const statuses = await api(`repos/${repo}/commits/${sha}/statuses?per_page=100&page=${page}`)
    const status = statuses.find(item => item.context === 'api-staging-smoke' && item.creator?.login === 'github-actions[bot]')
    if (status) {
      if (status.state !== 'success') throw new Error('Selected SHA has no successful api-staging-smoke status')
      return
    }
    if (statuses.length < 100) throw new Error('Selected SHA has no successful api-staging-smoke status')
  }
}
export async function productionCommit(api, repo) {
  for (let page = 1; ; page++) {
    const deployments = await api(`repos/${repo}/deployments?environment=production&per_page=100&page=${page}`)
    for (const deployment of deployments) {
      if (deployment.environment !== 'production' || deployment.creator?.login !== 'github-actions[bot]') continue
      const statuses = await api(`repos/${repo}/deployments/${deployment.id}/statuses?per_page=100`)
      // GitHub adds `inactive` only to a deployment that had `success`: https://docs.github.com/en/rest/deployments/statuses
      const current = statuses.find(item => item.state !== 'inactive')
      if (current?.state === 'success' && /^[a-f0-9]{40}$/.test(deployment.sha)) return deployment.sha
    }
    if (deployments.length < 100) throw new Error('No successful production deployment establishes the migration baseline')
  }
}
export function migrationFiles(changed) {
  return changed.split('\n').filter(path => path.startsWith('src/Orbit.Infrastructure/Migrations/') && path.endsWith('.cs'))
}
const AI_CODE = /^src\/(Orbit\.Application\/Chat\/|Orbit\.Infrastructure\/AI\/|Orbit\.Infrastructure\/Services\/(Prompts\/|SystemPromptBuilder|AiIntentService|Agent(Catalog|Operation)|Pending|Conversation|ModelToolPayload))/
/** A hotfix is the commit that production serves plus repairs that `main` already holds, with no migration and no AI change. */
export function requireHotfix(git, baseline, sha) {
  if (git('merge-base', baseline, sha).trim() !== baseline) throw new Error(`Make the hotfix branch again from ${baseline}, the commit that production serves, and cherry-pick the repair`)
  const missing = git('cherry', 'refs/remotes/origin/main', sha, baseline).split('\n').filter(line => line.startsWith('+'))
  if (missing.length) throw new Error(`Merge these commits into main first, then cherry-pick the merged commits: ${missing.map(line => line.slice(2)).join(', ')}`)
  const changed = git('diff', '--name-only', baseline, sha)
  const migrations = migrationFiles(changed)
  if (migrations.length) throw new Error(`Move the migration out of this hotfix and ship it in a release from main: ${migrations.join(', ')}`)
  const ai = changed.split('\n').filter(path => AI_CODE.test(path))
  if (ai.length) throw new Error(`Move the AI code out of this hotfix and ship it in a release from main, where the evaluation runs: ${ai.join(', ')}`)
}
export async function freshExport(files, { request, postgresId, pause = ms => new Promise(done => setTimeout(done, ms)) }) {
  if (!files.length) return ''
  if (!postgresId) throw new Error(`RENDER_PRODUCTION_POSTGRES_ID is required for migration files: ${files.join(', ')}`)
  const endpoint = `https://api.render.com/v1/postgres/${encodeURIComponent(postgresId)}/export`
  const previous = new Set((await request(endpoint)).map(item => item.id))
  await request(endpoint, 'POST')
  for (let attempt = 0; attempt < 80; attempt++) {
    const exports = await request(endpoint)
    const completed = exports.find(item => !previous.has(item.id) && typeof item.id === 'string' && item.id.length > 0 && /^https:\/\//.test(item.url ?? ''))
    if (completed) return completed.id
    await pause(15_000)
  }
  throw new Error(`No fresh completed Render export id for migration files: ${files.join(', ')}`)
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    const { GITHUB_REPOSITORY: repo, COMMIT_SHA: sha, FORCE_UNSTAGED: force, OVERRIDE_REASON: reason, RELEASE_BRANCH: branch = 'main' } = process.env
    if (!/^[a-f0-9]{40}$/.test(sha ?? '')) throw new Error('Release admission requires COMMIT_SHA')
    const api = (path, method = 'GET') => JSON.parse(execFileSync('/usr/bin/gh', method === 'GET' ? ['api', path] : ['api', '--method', method, path], { encoding: 'utf8' }) || '{}')
    const summary = text => { if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, `${text}\n`) }
    switch (process.argv[2]) {
      case 'ci': requireReason(force === 'true', reason); await requireCI(api, repo, sha, { branch }); break
      case 'hotfix': requireHotfix((...args) => execFileSync('/usr/bin/git', args, { encoding: 'utf8' }), await productionCommit(api, repo), sha); break
      case 'smoke':
        await requireSmoke(api, repo, sha, force === 'true', reason)
        if (force === 'true') summary(`Staging override reason: ${reason}`)
        break
      case 'export': {
        const baseline = await productionCommit(api, repo)
        const files = migrationFiles(execFileSync('/usr/bin/git', ['diff', '--name-only', baseline, sha, '--', 'src/Orbit.Infrastructure/Migrations/'], { encoding: 'utf8' }))
        const request = async (url, method = 'GET') => {
          const response = await fetch(url, { method, headers: { Authorization: `Bearer ${process.env.RENDER_API_KEY}` }, signal: AbortSignal.timeout(30_000), redirect: 'error' })
          if (!response.ok) throw new Error(`Render export ${method} returned HTTP ${response.status}`)
          if (method === 'POST') {
            if (response.status !== 202) throw new Error('Render did not accept export creation')
            await response.body?.cancel()
            return
          }
          return response.json()
        }
        const id = await freshExport(files, { request, postgresId: process.env.RENDER_PRODUCTION_POSTGRES_ID })
        if (process.env.GITHUB_OUTPUT) appendFileSync(process.env.GITHUB_OUTPUT, `render_export_id=${id}\n`)
        summary(`Production migration baseline: ${baseline}\nMigration files: ${files.join(', ') || 'none'}\nRender export id: ${id || 'not required'}`)
        break
      }
      default: throw new Error('Usage: release-admission.mjs ci|hotfix|smoke|export')
    }
    console.log('Release admission passed')
  } catch (error) {
    console.error(error.message)
    process.exitCode = 1
  }
}
