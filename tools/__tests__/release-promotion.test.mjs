import assert from "node:assert/strict"
import { test } from "node:test"
import { job, replayCommand, script, step } from "./_release-replay.mjs"

const fixture = {
  deployments: [{ id: 7413456935, sha: "994b43a2f6b4cc9ee20f6f854cc6fc7acd1a9df3", environment: "staging", payload: {}, creator: { login: "github-actions[bot]" } }],
  statuses: [{ id: 20911869611, state: "success", environment: "staging" }],
}
const sha = fixture.deployments[0].sha
const digest = "sha256:" + "a".repeat(64)
const repository = "thomasluizon/orbit-api"
const deploymentId = fixture.deployments[0].id

function replay(jobName, stepName, deployments = fixture.deployments, statuses = fixture.statuses, exit = 0, forceUnstaged = false, imageEnvironment = {}) {
  return replayCommand(script(step(job(jobName), stepName)), {
    gh: {
      id: deploymentId,
      exit,
      routes: {
        [`repos/${repository}/deployments?sha=${sha}&environment=staging&per_page=1`]: deployments,
        [`repos/${repository}/deployments/${deploymentId}/statuses`]: statuses,
      },
    },
    dockerInspect: `ghcr.io/example-owner/orbit-api@${digest}`,
    env: {
      COMMIT_SHA: sha, FORCE_UNSTAGED: String(forceUnstaged), OVERRIDE_REASON: "", RENDER_EXPORT_ID: "",
      IMAGE_DIGEST: digest, IMAGE_OWNER: "example-owner", GITHUB_REPOSITORY: repository,
      RENDER_LOG_URL: "https://dashboard.render.com/web/service/deploys/deploy",
      ...imageEnvironment,
    },
  })
}

function recordedImage() {
  const result = replay("staging", "Record deployment")
  assert.equal(result.status, 0, result.stdout + result.stderr)
  assert.equal(result.calls.length, 2)
  const body = JSON.parse(result.calls[0].input)
  assert.equal(body.ref, sha)
  assert.equal(body.environment, "staging")
  assert.equal(body.payload.image_digest, digest)
  assert.equal(JSON.parse(result.calls[1].input).state, "success")
  return { ...fixture.deployments[0], payload: body.payload }
}

test("production promotes the digest emitted by the successful staging record for its selected SHA", () => {
  const record = recordedImage()
  const result = replay("production", "Resolve verified staging image", [record])
  assert.equal(result.status, 0, result.stdout + result.stderr)
  assert.equal(result.output, `digest=${digest}\n`)
  assert.match(result.summary, new RegExp(sha))
  assert.match(result.summary, new RegExp(digest))
  assert.equal(result.calls.length, 2)
  const production = job("production")
  assert.doesNotMatch(production, /commitId/)
  assert.ok(production.indexOf("Require healthy staging commit") < production.indexOf("Resolve verified staging image"))
  assert.ok(production.indexOf("Resolve verified staging image") < production.indexOf("Trigger and monitor Render deploy"))
  for (const stepName of ["Trigger and monitor Render deploy", "Verify API health and live commit"]) {
    assert.match(step(production, stepName), /IMAGE_DIGEST: \$\{\{ steps.image.outputs.digest \}\}/)
  }
  const staging = job("staging")
  assert.ok(staging.indexOf("Verify staging health and live commit") < staging.indexOf("Record deployment"))
})

test("missing, legacy, malformed and unrelated staging records cannot supply a production image", () => {
  const record = recordedImage()
  for (const records of [
    [], fixture.deployments, [{ ...record, sha: "b".repeat(40) }],
    [{ ...record, creator: { login: "operator" } }], [{ ...record, payload: { image_digest: "latest" } }],
  ]) {
    const result = replay("production", "Resolve verified staging image", records)
    assert.notEqual(result.status, 0, JSON.stringify(records))
    assert.equal(result.output, "")
    assert.equal(result.calls.length, 1)
  }
})

test("a recorded digest still requires staging success and successful GitHub reads", () => {
  const record = recordedImage()
  for (const statuses of [[], [{ state: "failure" }], [{ state: "pending" }], null, {}]) {
    const result = replay("production", "Resolve verified staging image", [record], statuses)
    assert.notEqual(result.status, 0, JSON.stringify(statuses))
    assert.equal(result.output, "")
  }
  const unavailable = replay("production", "Resolve verified staging image", [record], fixture.statuses, 1)
  assert.notEqual(unavailable.status, 0)
  assert.equal(unavailable.output, "")
})

test("only an explicit override without a successful staging image requests a production build", () => {
  const record = recordedImage()
  for (const [records, statuses] of [
    [[], fixture.statuses], [fixture.deployments, fixture.statuses],
    [[record], []], [[record], [{ state: "failure" }]], [[record], [{ state: "pending" }]],
  ]) {
    const refused = replay("production", "Resolve verified staging image", records, statuses)
    assert.notEqual(refused.status, 0)
    assert.equal(refused.output, "")
    const forced = replay("production", "Resolve verified staging image", records, statuses, 0, true)
    assert.equal(forced.status, 0, forced.stdout + forced.stderr)
    assert.equal(forced.output, "build_required=true\n")
  }
  const promoted = replay("production", "Resolve verified staging image", [record], fixture.statuses, 0, true)
  assert.equal(promoted.status, 0, promoted.stdout + promoted.stderr)
  assert.equal(promoted.output, `digest=${digest}\n`)
  const unavailable = replay("production", "Resolve verified staging image", [record], fixture.statuses, 1, true)
  assert.notEqual(unavailable.status, 0)
  assert.equal(unavailable.output, "")
})

test("a recorded digest that the current image repository cannot give is never promoted", () => {
  const record = recordedImage()
  const missing = { REGISTRY_EXIT: "1" }
  const refused = replay("production", "Resolve verified staging image", [record], fixture.statuses, 0, false, missing)
  assert.equal(refused.status, 1, refused.stdout + refused.stderr)
  assert.equal(refused.output, "")
  assert.match(refused.stdout, /::error::Cannot read ghcr\.io\/example-owner\/orbit-api@sha256:a{64}\./)
  const forced = replay("production", "Resolve verified staging image", [record], fixture.statuses, 0, true, missing)
  assert.equal(forced.status, 0, forced.stdout + forced.stderr)
  assert.equal(forced.output, "build_required=true\n")
})

test("the selected production digest reaches the deploy, verification and deployment record", () => {
  const built = "sha256:" + "b".repeat(64)
  for (const [staged, image, expected] of [[digest, "", digest], ["", built, built]]) {
    const result = replay("production", "Select production image", undefined, undefined, 0, false,
      { STAGING_IMAGE_DIGEST: staged, BUILT_IMAGE_DIGEST: image })
    assert.equal(result.status, 0, result.stdout + result.stderr)
    assert.equal(result.output, `digest=${expected}\n`)
    assert.match(result.summary, new RegExp(expected))
  }
  for (const value of ["", "latest", "sha256:" + "a".repeat(63), digest + "\n"]) {
    const result = replay("production", "Select production image", undefined, undefined, 0, false,
      { STAGING_IMAGE_DIGEST: "", BUILT_IMAGE_DIGEST: value })
    assert.notEqual(result.status, 0)
    assert.equal(result.output, "")
  }
  const recorded = replay("production", "Record deployment", undefined, undefined, 0, false,
    { OVERRIDE_REASON: "Emergency repair with staging unavailable", RENDER_EXPORT_ID: "export-proof" })
  assert.equal(recorded.status, 0, recorded.stdout + recorded.stderr)
  const body = JSON.parse(recorded.calls[0].input)
  assert.equal(body.ref, sha)
  assert.equal(body.environment, "production")
  assert.equal(body.payload.override_reason, "Emergency repair with staging unavailable")
  assert.equal(body.payload.render_export_id, "export-proof")
  assert.equal(body.payload.image_digest, digest)
  for (const stepName of ["Trigger and monitor Render deploy", "Verify API health and live commit", "Record deployment", "Summarize release"]) {
    assert.match(step(job("production"), stepName), /IMAGE_DIGEST: \$\{\{ steps.image.outputs.digest \}\}/)
  }
})
