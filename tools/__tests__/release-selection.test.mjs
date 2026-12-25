import assert from "node:assert/strict"
import { execFileSync } from "node:child_process"
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { test } from "node:test"
import { job, replay, replayCommand, root, script, step } from "./_release-replay.mjs"

const healthy = { status: "Healthy", commit: "49c0442128380129c5bfe7749c7baf62c4e5bcf9" }
const otherSha = "377eca519ab8d5e5f5eb41b05b448f42db88d589"

const selectionEnv = {
  GITHUB_REF: "refs/heads/main", RELEASE_ENVIRONMENT: "staging", RELEASE_BRANCH: "main",
  RELEASE_SHA: healthy.commit, DISPATCH_SHA: otherSha, FORCE_UNSTAGED: "false", OVERRIDE_REASON: "",
}

test("a valid dispatch selection outputs its SHA", () => {
  const result = replay(script(step(job("prepare"), "Validate release selection")), selectionEnv)
  assert.equal(result.status, 0, result.stdout + result.stderr)
  assert.equal(result.output, `sha=${healthy.commit}\n`)
})

test("production defaults to the dispatch commit and accepts an explicit full SHA", () => {
  const source = script(step(job("prepare"), "Validate release selection"))
  for (const sha of ["", healthy.commit]) {
    const result = replay(source, { ...selectionEnv, RELEASE_ENVIRONMENT: "production", RELEASE_SHA: sha })
    assert.equal(result.status, 0, result.stdout + result.stderr)
    assert.equal(result.output, `sha=${sha || otherSha}\n`)
  }
})

test("production accepts a hotfix branch, and the workflow proves that it is a hotfix", () => {
  const prepare = job("prepare")
  const result = replay(script(step(prepare, "Validate release selection")), { ...selectionEnv, RELEASE_ENVIRONMENT: "production", RELEASE_BRANCH: "hotfix/3084-repair" })
  assert.equal(result.status, 0, result.stdout + result.stderr)
  assert.equal(result.output, `sha=${healthy.commit}\n`)
  const proof = step(prepare, "Require a hotfix of the production commit")
  assert.match(proof, /if: startsWith\(inputs\.branch, 'hotfix\/'\)/)
  assert.match(proof, /release-admission\.mjs hotfix/)
  assert.match(step(prepare, "Require green release CI"), /RELEASE_BRANCH: \$\{\{ inputs\.branch \}\}/)
})

test("invalid dispatch selections fail before checkout", () => {
  const source = script(step(job("prepare"), "Validate release selection"))
  for (const env of [
    { RELEASE_SHA: "" }, { RELEASE_SHA: healthy.commit.slice(0, 8) },
    { RELEASE_SHA: "g".repeat(40) }, { RELEASE_SHA: `${healthy.commit}\n${otherSha}` },
    { RELEASE_BRANCH: "refs/heads/main" }, { RELEASE_BRANCH: "" },
    { RELEASE_BRANCH: "../main" }, { RELEASE_BRANCH: "main:other" },
    { GITHUB_REF: "refs/heads/feature/change" },
    { RELEASE_ENVIRONMENT: "production", RELEASE_BRANCH: "feature/change" },
    { RELEASE_ENVIRONMENT: "production", RELEASE_BRANCH: "hotfix/" },
    { RELEASE_ENVIRONMENT: "production", RELEASE_BRANCH: "feature/hotfix/change" },
  ]) {
    const result = replay(source, { ...selectionEnv, ...env })
    assert.notEqual(result.status, 0, JSON.stringify(env))
    assert.equal(result.output, "")
  }
})

test("a moved branch keeps the planned ancestor and rejects an unrelated commit or wrong checkout", () => {
  const resolveStep = step(job("prepare"), "Resolve commit")
  const directory = mkdtempSync(join(tmpdir(), "orbit-release-git-"))
  const git = (...args) => execFileSync("git", args, { cwd: directory, encoding: "utf8" }).trim()
  try {
    git("init", "--quiet")
    git("config", "user.name", "Release test")
    git("config", "user.email", "release-test@example.org")
    writeFileSync(join(directory, "file"), "planned")
    git("add", "file")
    git("commit", "--quiet", "-m", "Planned commit")
    const planned = git("rev-parse", "HEAD")
    writeFileSync(join(directory, "file"), "branch moved")
    git("commit", "--quiet", "-am", "Moved branch")
    const moved = git("rev-parse", "HEAD")
    git("update-ref", "refs/remotes/origin/main", moved)
    git("update-ref", "refs/remotes/origin/feature/change", planned)
    git("checkout", "--quiet", "--detach", planned)
    const result = replay(script(resolveStep), { RELEASE_SHA: planned, RELEASE_BRANCH: "main" }, directory)
    assert.equal(result.status, 0, result.stdout + result.stderr)
    assert.equal(result.output, `sha=${planned}\n`)
    const wrongCheckout = replay(script(resolveStep), { RELEASE_SHA: moved, RELEASE_BRANCH: "main" }, directory)
    assert.notEqual(wrongCheckout.status, 0)
    assert.equal(wrongCheckout.output, "")
    git("checkout", "--quiet", "--detach", moved)
    const unrelated = replay(script(resolveStep), { RELEASE_SHA: moved, RELEASE_BRANCH: "feature/change" }, directory)
    assert.notEqual(unrelated.status, 0)
    assert.equal(unrelated.output, "")
    git("checkout", "--quiet", "--detach", planned)
    const feature = replay(script(resolveStep), { RELEASE_SHA: planned, RELEASE_BRANCH: "feature/change" }, directory)
    assert.equal(feature.status, 0, feature.stdout + feature.stderr)
  } finally {
    rmSync(directory, { recursive: true, force: true })
  }
})

function stagingGate(body, { force = "false", reason = "", smoke = "success", transport = false, raw } = {}) {
  const production = job("production")
  const gate = step(production, "Require healthy staging commit")
  assert.ok(production.indexOf(gate) < production.indexOf("      - name: Trigger and monitor Render deploy"))
  assert.match(gate, /FORCE_UNSTAGED: \$\{\{ inputs.force_unstaged \}\}/)
  const res = replayCommand(script(gate), { responses: [{ body, raw, transport }], smokeStatus: smoke, env: { COMMIT_SHA: healthy.commit, FORCE_UNSTAGED: force, OVERRIDE_REASON: reason, GITHUB_REPOSITORY: "thomasluizon/orbit-api" } })
  return { ...res, calls: JSON.stringify(res.calls) }
}

test("production admits only the exact Healthy commit served by staging", () => {
  const result = stagingGate(healthy)
  assert.equal(result.status, 0, result.stdout + result.stderr)
  assert.match(result.calls, /https:\/\/api-staging\.useorbit\.org\/health/)
  assert.match(result.calls, /--fail-with-body/)
  assert.match(result.calls, /--max-time/)
  assert.match(result.summary, /force_unstaged: false/)
  for (const body of [
    { ...healthy, commit: otherSha }, { ...healthy, commit: healthy.commit.slice(0, 8) },
    { ...healthy, status: "Unhealthy" }, { ...healthy, status: "healthy" },
    { status: "Healthy" }, { commit: healthy.commit }, null, [healthy],
  ]) {
    const rejected = stagingGate(body)
    assert.notEqual(rejected.status, 0, JSON.stringify(body))
  }
  for (const options of [{ transport: true }, { raw: "invalid JSON" }]) {
    assert.notEqual(stagingGate(healthy, options).status, 0)
  }
})

test("an explicit staging override is recorded and can release while staging is unavailable", () => {
  const result = stagingGate(null, { force: "true", reason: "Staging unavailable during emergency repair", transport: true })
  assert.equal(result.status, 0, result.stdout + result.stderr)
  assert.match(result.summary, /force_unstaged: true/)
  assert.match(result.summary, new RegExp(healthy.commit))
  assert.match(result.stdout, /::notice::/)
  assert.match(result.summary, /Staging unavailable during emergency repair/)
})

test("the image owner is the lowercased repository owner and both jobs read it from prepare", () => {
  const result = replay(script(step(job("prepare"), "Resolve lowercase image owner")), { GITHUB_REPOSITORY_OWNER: "Example-Owner" })
  assert.equal(result.status, 0, result.stderr)
  assert.equal(result.output, "owner=example-owner\n")
  for (const name of ["production", "staging"]) {
    assert.match(job(name), /IMAGE_OWNER: \$\{\{ needs\.prepare\.outputs\.image_owner \}\}/)
  }
})

test("both deployments, verifiers and summaries use the prepared SHA", () => {
  for (const name of ["production", "staging"]) {
    const source = job(name)
    const summary = replay(script(step(source, "Summarize release")), { COMMIT_SHA: healthy.commit, IMAGE_OWNER: "example-owner", IMAGE_DIGEST: "sha256:" + "a".repeat(64) })
    assert.equal(summary.status, 0, summary.stderr)
    assert.match(summary.summary, new RegExp(`Deployed SHA: ${healthy.commit}`))
    assert.match(summary.summary, new RegExp(name))
  }
})


test("the image source check accepts only the selected commit reachable from the branch", () => {
  const staging = job("staging")
  const directory = mkdtempSync(join(tmpdir(), "orbit-image-source-"))
  const git = (...args) => execFileSync("git", args, { cwd: directory, encoding: "utf8" }).trim()
  try {
    git("init", "--quiet", "release-source")
    git("-C", "release-source", "config", "user.name", "Release test")
    git("-C", "release-source", "config", "user.email", "release-test@example.org")
    writeFileSync(join(directory, "release-source", "file"), "planned")
    git("-C", "release-source", "add", "file")
    git("-C", "release-source", "commit", "--quiet", "-m", "Planned commit")
    const sha = git("-C", "release-source", "rev-parse", "HEAD")
    git("-C", "release-source", "update-ref", "refs/remotes/origin/main", sha)
    const source = script(step(staging, "Verify image source")).replace(".github/scripts/render-release.sh", '"$RENDER_RELEASE_SCRIPT"')
    const env = { RENDER_RELEASE_SCRIPT: join(root, ".github/scripts/render-release.sh"), RELEASE_BRANCH: "main" }
    assert.equal(replay(source, { ...env, COMMIT_SHA: sha }, directory).status, 0)
    assert.notEqual(replay(source, { ...env, COMMIT_SHA: otherSha }, directory).status, 0)
    assert.notEqual(replay(source, { ...env, COMMIT_SHA: sha, RELEASE_BRANCH: "other" }, directory).status, 0)
  } finally {
    rmSync(directory, { recursive: true, force: true })
  }
})

test("production staging admission requires smoke status and a written override reason", () => {
  assert.notEqual(stagingGate(healthy, { smoke: "pending" }).status, 0)
  assert.notEqual(stagingGate(healthy, { smoke: "failure" }).status, 0)
  assert.notEqual(stagingGate(null, { force: "true", reason: " " }).status, 0)
  const selection = script(step(job("prepare"), "Validate release selection"))
  assert.notEqual(replay(selection, { ...selectionEnv, FORCE_UNSTAGED: "true", OVERRIDE_REASON: "" }).status, 0)
})

function evalRunName(template, inputs) {
  const evalPart = expr => {
    const t = expr.trim()
    if (t.startsWith("'") && t.endsWith("'")) return t.slice(1, -1)
    if (t.startsWith("inputs.")) return inputs[t.slice(7)] ?? ""
    const fmt = /^format\('([^']*)',\s*([^)]+)\)$/.exec(t)
    if (fmt) return fmt[1].replace("{0}", String(evalPart(fmt[2])))
    throw new Error(`Unsupported expression: ${t}`)
  }
  return template.replace(/\$\{\{\s*(.*?)\s*\}\}/g, (_, raw) => {
    const val = raw.split("||").map(branch => branch.split("&&").reduce((acc, part) => (acc ? evalPart(part) : ""), true)).find(Boolean)
    return String(val ?? "")
  })
}

test("release.yml keeps workflow name Release API and appends the built SHA to run-name when given", () => {
  const yml = readFileSync(new URL("../../.github/workflows/release.yml", import.meta.url), "utf8")
  assert.equal(yml.match(/^name:\s*(.+)$/m)?.[1], "Release API")
  const runName = yml.match(/^run-name:\s*(.+)$/m)?.[1]
  assert.equal(runName, "Release API ${{ inputs.environment }}${{ inputs.sha && format(' at {0}', inputs.sha) || '' }}")
  assert.equal(evalRunName(runName, { environment: "staging", sha: healthy.commit }), `Release API staging at ${healthy.commit}`)
  assert.equal(evalRunName(runName, { environment: "production", sha: healthy.commit }), `Release API production at ${healthy.commit}`)
  assert.equal(/ at ([a-f0-9]{40})$/.exec(evalRunName(runName, { environment: "staging", sha: healthy.commit }))?.[1], healthy.commit)
  assert.equal(evalRunName(runName, { environment: "production", sha: "" }), "Release API production")
  assert.equal(/ at ([a-f0-9]{40})$/.exec(evalRunName(runName, { environment: "production" })), null)
})
