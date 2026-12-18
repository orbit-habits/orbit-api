import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { test } from "node:test"

const read = environment => readFileSync(new URL(`./${environment}.tf`, import.meta.url), "utf8")
const block = (configuration, name) => {
  const resource = configuration.match(new RegExp(`^resource "render_web_service" "${name}" \\{([\\s\\S]*?)^\\}`, "m"))
  assert.ok(resource, `Missing ${name}`)
  return resource[1]
}
const planOf = body => body.match(/^\s*plan\s*=\s*"([^"]+)"/m)?.[1]

for (const environment of ["production", "staging"]) {
  const configuration = read(environment)
  for (const service of ["api", "web"]) {
    const name = `${environment}_${service}`
    test(`${name} carries the shutdown allowance supported by its plan`, () => {
      const body = block(configuration, name)
      if (environment === "production") {
        assert.notEqual(planOf(body), "free")
        assert.match(body, /^\s*max_shutdown_delay_seconds\s*=\s*300\s*$/m)
      } else {
        assert.doesNotMatch(body, /^\s*max_shutdown_delay_seconds\s*=/m)
      }
    })
  }
}

test("staging_api has the CPU of production_api, so a staging latency measure holds for production", () => {
  const production = planOf(block(read("production"), "production_api"))
  assert.ok(production, "production_api has no plan")
  assert.equal(planOf(block(read("staging"), "staging_api")), production)
})

