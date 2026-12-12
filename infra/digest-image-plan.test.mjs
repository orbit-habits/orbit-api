import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { test } from "node:test"
import { changedAttributes, settleDigestImage } from "./digest-image-plan.mjs"

const readBack = () => JSON.parse(readFileSync(new URL("./fixtures/web-digest-readback.json", import.meta.url), "utf8")).resource_changes[0].change

test("settles the @sha256 read-back of an unchanged digest into a no-op", () => {
  const settled = settleDigestImage(readBack())
  assert.deepEqual(settled.actions, ["no-op"])
  assert.deepEqual(changedAttributes(settled), [])
})

test("accepts the full digest as the suffix and leaves the input unchanged", () => {
  const full = readBack()
  full.before.runtime_source.image.image_url = `ghcr.io/orbit-habits/orbit-web@${full.before.runtime_source.image.digest}`
  const before = structuredClone(full)
  assert.deepEqual(settleDigestImage(full).actions, ["no-op"])
  assert.deepEqual(full, before)
})

test("keeps a change that is not an update or has no image", () => {
  const create = { actions: ["create"], before: null, after: {} }
  assert.equal(settleDigestImage(create), create)
  const plain = { actions: ["update"], before: { plan: "free" }, after: { plan: "starter" } }
  assert.equal(settleDigestImage(plain), plain)
  assert.equal(settleDigestImage(undefined), undefined)
})

test("keeps the update when the registry path or the digest changes", () => {
  const registry = readBack()
  registry.after.runtime_source.image.image_url = "ghcr.io/other/orbit-web"
  assert.equal(settleDigestImage(registry), registry)
  const digest = readBack()
  digest.before.runtime_source.image.digest = "sha256:" + "d".repeat(64)
  assert.equal(settleDigestImage(digest), digest)
})

test("keeps a known change of an attribute that the framework can mark unknown", () => {
  const scaled = readBack()
  delete scaled.after_unknown.num_instances
  scaled.after.num_instances = 2
  const settled = settleDigestImage(scaled)
  assert.deepEqual(settled.actions, ["update"])
  assert.deepEqual(changedAttributes(settled), ["num_instances"])
})
