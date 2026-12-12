import assert from "node:assert/strict"
import { spawnSync } from "node:child_process"
import { readFileSync } from "node:fs"
import { dirname, join } from "node:path"
import { fileURLToPath } from "node:url"
import { test } from "node:test"
import { checkPlan } from "./check-web-plan.mjs"

const root = dirname(fileURLToPath(import.meta.url))
const fixture = name => JSON.parse(readFileSync(join(root, "fixtures", name), "utf8"))

test("rejects an in-place web update and names changed attributes", () => {
  const issues = checkPlan(fixture("web-update.json"))
  assert.equal(issues.length, 1)
  assert.match(issues[0], /render_web_service\.staging_web/)
  assert.match(issues[0], /health_check_path/)
  assert.match(issues[0], /runtime_source/)
})

test("allows web creation", () => {
  assert.deepEqual(checkPlan(fixture("web-create.json")), [])
})

test("allows an unrelated service update", () => {
  assert.deepEqual(checkPlan(fixture("unrelated-update.json")), [])
})

for (const address of ["render_web_service.production_web", "render_web_service.staging_web"]) {
  test(`guards ${address} and rejects replacement`, () => {
    const update = fixture("web-update.json")
    update.resource_changes[0].address = address
    assert.ok(checkPlan(update)[0].includes(address))
    update.resource_changes[0].change.actions = ["delete", "create"]
    assert.match(checkPlan(update)[0], /replacement/)
    update.resource_changes[0].change.actions = ["create", "delete"]
    assert.match(checkPlan(update)[0], /replacement/)
  })
}

test("rejects deletion of a web service", () => {
  const deletion = fixture("web-update.json")
  deletion.resource_changes[0].change.actions = ["delete"]
  deletion.resource_changes[0].change.after = null
  assert.match(checkPlan(deletion)[0], /deletion of render_web_service\.staging_web/)
})

test("reads Terraform plan JSON from standard input", () => {
  const run = name => spawnSync(process.execPath, [join(root, "check-web-plan.mjs")], {
    input: readFileSync(join(root, "fixtures", name), "utf8"),
    encoding: "utf8",
  })
  const update = run("web-update.json")
  assert.equal(update.status, 1)
  assert.match(update.stderr, /Blocked in-place update/)
  const creation = run("web-create.json")
  assert.equal(creation.status, 0)
  assert.match(creation.stdout, /guard passed/)
})

const readBack = (address = "render_web_service.staging_web") => {
  const plan = fixture("web-digest-readback.json")
  plan.resource_changes[0].address = address
  return plan
}
const image = plan => plan.resource_changes[0].change.after.runtime_source.image

for (const address of ["render_web_service.production_web", "render_web_service.staging_web"]) {
  test(`allows the @sha256 read-back of an unchanged digest on ${address}`, () => {
    assert.deepEqual(checkPlan(readBack(address)), [])
  })
}

test("allows the @sha256 read-back when the plan holds a null tag", () => {
  const plan = readBack()
  delete plan.resource_changes[0].change.after_unknown.runtime_source.image.tag
  image(plan).tag = null
  assert.deepEqual(checkPlan(plan), [])
})

test("rejects a changed image repository behind the @sha256 read-back", () => {
  const plan = readBack()
  image(plan).image_url = "ghcr.io/other/orbit-web"
  const issues = checkPlan(plan)
  assert.equal(issues.length, 1)
  assert.match(issues[0], /runtime_source/)
})

test("rejects a changed digest behind the @sha256 read-back", () => {
  const plan = readBack()
  image(plan).digest = "sha256:" + "a".repeat(64)
  assert.equal(checkPlan(plan).length, 1)
})

test("rejects a repository that only starts with the live one", () => {
  const plan = readBack()
  plan.resource_changes[0].change.before.runtime_source.image.image_url = "ghcr.io/orbit-habits/orbit-web-old@sha256"
  assert.equal(checkPlan(plan).length, 1)
})

test("rejects another attribute change next to the @sha256 read-back", () => {
  const plan = readBack()
  plan.resource_changes[0].change.after.health_check_path = "/api/health-probe"
  const issues = checkPlan(plan)
  assert.equal(issues.length, 1)
  assert.match(issues[0], /health_check_path/)
  assert.doesNotMatch(issues[0], /runtime_source/)
})

test("rejects a configured tag that differs from the live tag", () => {
  const plan = readBack()
  delete plan.resource_changes[0].change.after_unknown.runtime_source.image.tag
  image(plan).tag = "latest"
  assert.equal(checkPlan(plan).length, 1)
})

test("rejects a replacement of a digest image", () => {
  const plan = readBack()
  plan.resource_changes[0].change.actions = ["delete", "create"]
  assert.match(checkPlan(plan)[0], /replacement/)
})
