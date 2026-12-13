import assert from "node:assert/strict"
import { readdirSync, readFileSync } from "node:fs"
import { join, resolve } from "node:path"
import { test } from "node:test"
import { withReplaySandbox } from "./_release-replay.mjs"

const [root, sha, oldSha] = [resolve(import.meta.dirname, "../.."), "66bb9f0bc5734ac05592091be7b803c98a949d8a", "15067e9e230fe7dd7d595cfe0cbac3f2396dbe57"]
const [workflowsDir, holdMs, imageOwner, imageDigest, stripeVersion] = [join(root, ".github/workflows"), 60_000, "orbit-habits", `sha256:${"a".repeat(64)}`, "2026-08-26.dahlia"]

function parseStep(raw) {
  const text = raw.replace(/^      - /, "        ")
  const [name, id, ifAlways] = [text.match(/^        name:\s*(.+)$/m)?.[1]?.trim() ?? "<unnamed>", text.match(/^        id:\s*(\S+)$/m)?.[1], /^        if:.*always\(\)/m.test(text)]
  const runHeader = text.match(/^        run:\s*(.*)$/m)
  if (!runHeader) return { name, id, ifAlways, run: null }
  const mode = runHeader[1].trim()
  if (!/^[|>][-+]?$/.test(mode)) return { name, id, ifAlways, run: mode.replace(/^(['"])(.*)\1$/, "$2") }
  const lines = text.slice(runHeader.index + runHeader[0].length + 1).split("\n")
  const end = lines.findIndex(line => line !== "" && !line.startsWith("          "))
  const block = (end < 0 ? lines : lines.slice(0, end)).map(line => line.slice(10))
  return { name, id, ifAlways, run: mode.startsWith("|") ? block.join("\n") : block.join(" ") }
}
function parseDeployJobs(workflowText) {
  const jobsSection = workflowText.split("\njobs:\n")[1]?.split(/\n\S/)[0] ?? ""
  return jobsSection.split(/\n(?=  [A-Za-z0-9_-]+:\s*\n)/).filter(c => c.startsWith("  ")).flatMap(chunk => {
    const jobName = chunk.match(/^  ([A-Za-z0-9_-]+):/)[1]
    const stepsPart = chunk.split(/^    steps:\s*$/m)[1]?.split(/^    [A-Za-z0-9_-]+:\s*$/m)[0] ?? ""
    const steps = stepsPart.split(/\n(?=      - )/).filter(s => s.trimStart().startsWith("- ")).map(s => parseStep(s.trimStart().replace(/^- /, "      - ")))
    const deployIndex = steps.findIndex(step => step.run && /\brender_deploy\b/.test(step.run))
    return deployIndex < 0 ? [] : [{ name: jobName, postDeploySteps: steps.slice(deployIndex + 1).filter(step => step.run !== null) }]
  })
}

function verifyPostDeploy(jobName, steps, variant) {
  const [serviceId, imageRef] = [`srv-${jobName}`, `ghcr.io/${imageOwner}/orbit-api@${imageDigest}`]
  return withReplaySandbox({
    cwd: root, swap: { sha, oldSha, variant, serviceId, imageRef, stripeVersion },
    env: { COMMIT_SHA: sha, IMAGE_OWNER: imageOwner, IMAGE_DIGEST: imageDigest, RENDER_API_KEY: "test-key", RENDER_SERVICE_ID: serviceId, RENDER_LOG_URL: `https://dashboard.render.com/web/${serviceId}/deploys/dep-1`, RENDER_EXPORT_ID: "", OVERRIDE_REASON: "", GITHUB_REPOSITORY: `${imageOwner}/orbit-api`, GH_TOKEN: "test-token", SMOKE_TEST_EMAIL: "smoke@example.test", SMOKE_TEST_CODE: "123456", SMOKE_BOT_BYPASS: "test-bypass" },
  }, ({ runStep, readState }) => {
    const [errors, outcomes, firstNewHealth] = [[], {}, new Map()]
    let [executed, failed] = [0, false]
    for (const step of steps) {
      if (failed && !step.ifAlways) continue
      executed += 1
      const res = runStep(step.run, { SMOKE_OUTCOME: outcomes.smoke ?? "success" })
      if (step.id) outcomes[step.id] = res.status === 0 ? "success" : "failure"
      if (res.status !== 0) { failed = true; errors.push(`Assertion A: ${jobName} (${variant}) step "${step.name}" exited ${res.status}: ${(res.stderr || res.stdout).trim().replace(/\s+/g, " ")}`) }
    }
    const state = readState()
    for (const item of state.unexpected) errors.push(`Unexpected target in ${jobName} (${variant}): ${item}`)
    for (const call of state.calls.filter(c => c.host === "api.useorbit.org" || c.host === "api-staging.useorbit.org")) {
      if (call.path === "/health") { if (call.http === 200 && call.commit === sha && !firstNewHealth.has(call.host)) firstNewHealth.set(call.host, call.start) }
      else if (!firstNewHealth.has(call.host) || call.start - firstNewHealth.get(call.host) < holdMs) {
        errors.push(`Assertion B: ${jobName} (${variant}) read ${call.url} at ${(call.start / 1000).toFixed(3)}s before 60s hold (first healthy /health: ${firstNewHealth.has(call.host) ? `${(firstNewHealth.get(call.host) / 1000).toFixed(3)}s` : "none"})`)
      }
    }
    return { errors, executed, calls: state.calls }
  })
}
function scanOtherDeployWorkflows(files) {
  const [deployWorkflows, violations] = [[], []]
  for (const { file, content } of files) {
    const lines = content.split("\n")
    let deployLine = null
    for (let i = 0; i < lines.length && deployLine === null; i += 1) {
      let [cmd, end] = [lines[i], i]
      while (cmd.trimEnd().endsWith("\\") && end + 1 < lines.length) cmd = `${cmd.trimEnd().slice(0, -1)} ${lines[++end]}`
      const code = cmd.replace(/#.*$/, "")
      if (/\brender_deploy\b|api\.render\.com\/deploy\//.test(code) || (/api\.render\.com\/v1\/services\/[^\s"']+\/deploys(?:["'\s)]|$)/.test(code) && !/\s(?:--get|-G)\b/.test(code))) deployLine = end + 1
      i = end
    }
    if (deployLine === null) continue
    deployWorkflows.push(file)
    lines.slice(deployLine).forEach((l, off) => { if (/useorbit\.org/i.test(l.replace(/#.*$/, ""))) violations.push(`${file}:${deployLine + off + 1}: holds useorbit.org after Render deploy`) })
  }
  return { deployWorkflows, violations }
}
const deployJobs = parseDeployJobs(readFileSync(join(workflowsDir, "release.yml"), "utf8"))

test("release.yml post-deploy steps pass across production and staging under both instance-swap variants", () => {
  assert.deepEqual(deployJobs.map(job => job.name), ["production", "staging"])
  for (const job of deployJobs) {
    assert.ok(job.postDeploySteps.length >= 4)
    for (const variant of ["old-commit", "missing-stripe"]) {
      const outcome = verifyPostDeploy(job.name, job.postDeploySteps, variant)
      assert.deepEqual(outcome.errors, [])
      assert.equal(outcome.executed, job.postDeploySteps.length)
      assert.equal(outcome.calls.filter(call => call.path === "/health/stripe").length, 2)
    }
  }
})

test("reports the once-read Stripe fixture, premature smoke reads and unexpected curl URLs", () => {
  const production = deployJobs.find(job => job.name === "production")
  const fixtureSteps = production.postDeploySteps.map(s => ({ ...s, run: s.run.replace(".github/scripts/stripe-webhook-version.mjs", "tools/__tests__/fixtures/release-once-read.fixture.mjs") }))
  const [oldCommit, missing] = ["old-commit", "missing-stripe"].map(v => verifyPostDeploy("production", fixtureSteps, v))
  assert.equal(oldCommit.calls.filter(call => call.path === "/health/stripe").length, 1)
  assert.ok(oldCommit.errors.some(err => err.includes(`serves commit ${oldSha}, not ${sha}`)), oldCommit.errors.join("\n"))
  assert.equal(missing.calls.filter(call => call.path === "/health/stripe").length, 1)
  assert.ok(missing.errors.some(err => err.includes("is missing; the released build must serve it")), missing.errors.join("\n"))
  const smokeStep = production.postDeploySteps.find(step => step.run.includes("tools/release-smoke.mjs"))
  assert.ok(verifyPostDeploy("production", [smokeStep, production.postDeploySteps[0]], "old-commit").errors.some(err => err.startsWith("Assertion B:") && err.includes("/api/auth/send-code")))
  const shortHold = verifyPostDeploy("production", [{ name: "Unheld health", run: "curl -fsS https://api.useorbit.org/health > /dev/null && curl -fsS https://api.useorbit.org/health > /dev/null" }, smokeStep], "old-commit")
  assert.equal(shortHold.errors.filter(err => err.startsWith("Assertion A:")).length, 0)
  assert.ok(shortHold.errors.some(err => err.startsWith("Assertion B:") && err.includes("/api/auth/send-code")))
  assert.ok(verifyPostDeploy("production", [{ name: "Bad curl", run: "curl -s https://example.invalid/x || true" }], "old-commit").errors.some(err => err.includes("https://example.invalid/x")))
})

test("other workflows that create a Render deploy hold no useorbit.org URL after that line", () => {
  const files = readdirSync(workflowsDir).filter(f => /\.ya?ml$/.test(f) && f !== "release.yml").sort().map(file => ({ file, content: readFileSync(join(workflowsDir, file), "utf8") }))
  assert.deepEqual(scanOtherDeployWorkflows(files), { deployWorkflows: ["staging-reseed.yml"], violations: [] })
  const reseed = files.find(item => item.file === "staging-reseed.yml")
  assert.equal(scanOtherDeployWorkflows([{ file: reseed.file, content: `${reseed.content}\n          curl -fsS https://api-staging.useorbit.org/health\n` }]).violations.length, 1)
})
