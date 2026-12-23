import { test } from 'node:test'
import { spawnSync } from 'node:child_process'
import { existsSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import assert from 'node:assert/strict'
import { checkFile, checkPlan, planFixtureFiles, resourceType, versionMismatches } from './plan-fixtures.mjs'
import { fixtureTypes, liveProviderSchemas, recordProviders } from './record-provider-schema.mjs'

const root = fileURLToPath(new URL('../', import.meta.url))
const conformance = 'infra/fixtures/plan-conformance/'
const read = file => readFileSync(`${root}${file}`, 'utf8')
const json = file => JSON.parse(read(file))
const record = json('infra/evidence/terraform-provider-schema.json')
const check = (plan, file = 'plan.json') => checkPlan(plan, record, file)
const good = () => json(`${conformance}good-readback.json`)
const failsWith = (name, message) => assert.deepEqual(check(json(`${conformance}${name}.json`), name), [`${name}: render_web_service.staging_web: ${message}`])
const locks = { 'infra/.terraform.lock.hcl': read('infra/.terraform.lock.hcl'), 'infra/staging-database/.terraform.lock.hcl': read('infra/staging-database/.terraform.lock.hcl') }

test('every tracked plan fixture matches the recorded provider schema', () => {
  const files = planFixtureFiles(root)
  assert.deepEqual(files, [
    '.github/scripts/staging-reseed-plans.json',
    'infra/fixtures/production-plan-extras.json',
    'infra/fixtures/production-plan.json',
    'infra/fixtures/unrelated-update.json',
    'infra/fixtures/web-create.json',
    'infra/fixtures/web-digest-readback.json',
    'infra/fixtures/web-update.json',
  ])
  assert.deepEqual(files.flatMap(file => checkFile(file, json(file), record)), [])
})

test('the recorded plan of the provider passes unchanged', () => {
  assert.deepEqual(check(json('infra/fixtures/web-digest-readback.json')), [])
  assert.deepEqual(check(good()), [])
})

test('a computed attribute in neither after nor after_unknown fails rule 4', () => {
  failsWith('hand-written-readback', 'slug is in neither after nor after_unknown (rule 4)')
  const plan = json('infra/fixtures/unrelated-update.json')
  delete plan.resource_changes[0].change.after_unknown.custom_domains[0].id
  assert.deepEqual(check(plan), ['plan.json: render_web_service.staging_api: custom_domains[0].id is in neither after nor after_unknown (rule 4)'])
  const nested = good()
  delete nested.resource_changes[0].change.after_unknown.runtime_source.image.tag
  assert.deepEqual(check(nested), ['plan.json: render_web_service.staging_web: runtime_source.image.tag is in neither after nor after_unknown (rule 4)'])
})

test('a key that the schema does not hold fails rule 5 in before, after and after_unknown', () => {
  failsWith('unknown-attribute', 'after.image_tag is not an attribute of render_web_service (rule 5)')
  const plan = good()
  plan.resource_changes[0].change.before.runtime_source.image.repository = 'ghcr.io'
  plan.resource_changes[0].change.after_unknown.runtime_source.image.version = true
  assert.deepEqual(check(plan), [
    'plan.json: render_web_service.staging_web: before.runtime_source.image.repository is not an attribute of render_web_service (rule 5)',
    'plan.json: render_web_service.staging_web: after_unknown.runtime_source.image.version is not an attribute of render_web_service (rule 5)',
  ])
})

test('an unknown marker on an attribute that is not computed fails rule 6', () => {
  failsWith('non-computed-unknown', 'after_unknown.region is unknown, but render_web_service does not mark it computed (rule 6)')
})

test('a before that lacks an attribute of the schema fails rule 3 at each nested level', () => {
  const plan = good()
  delete plan.resource_changes[0].change.before.slug
  delete plan.resource_changes[0].change.before.runtime_source.image.tag
  assert.deepEqual(check(plan), [
    'plan.json: render_web_service.staging_web: before.slug is missing, render_web_service has this attribute (rule 3)',
    'plan.json: render_web_service.staging_web: before.runtime_source.image.tag is missing, render_web_service has this attribute (rule 3)',
  ])
})

test('an actions list outside the JSON format fails rule 2', () => {
  failsWith('unknown-action', 'actions ["update","create"] is not a list of the Terraform JSON format (rule 2)')
  for (const actions of [['no-op'], ['create'], ['read'], ['update'], ['delete'], ['delete', 'create'], ['create', 'delete']]) {
    const plan = good()
    plan.resource_changes[0].change.actions = actions
    assert.deepEqual(check(plan), [], JSON.stringify(actions))
  }
})

test('a resource type with no record fails rule 1', () => {
  assert.deepEqual(check(json(`${conformance}unknown-type.json`), 'unknown-type'), [
    'unknown-type: render_redis.staging_web: record the schema of render_redis in infra/evidence/ first (rule 1)',
  ])
})

test('a change with no before and no after runs only rules 1 and 2', () => {
  const plan = { resource_changes: [
    { address: 'render_postgres.staging', change: { actions: ['delete', 'create'] } },
    { address: 'render_redis.staging', change: { actions: ['update'] } },
    { address: 'render_env_group.staging_database', change: { actions: ['replace'] } },
  ] }
  assert.deepEqual(check(plan), [
    'plan.json: render_redis.staging: record the schema of render_redis in infra/evidence/ first (rule 1)',
    'plan.json: render_env_group.staging_database: actions ["replace"] is not a list of the Terraform JSON format (rule 2)',
  ])
})

test('the type comes from the address without module prefixes and instance keys', () => {
  assert.equal(resourceType({ address: 'cloudflare_dns_record.ses_dkim["transactional-0"]' }), 'cloudflare_dns_record')
  assert.equal(resourceType({ address: 'module.site["a.b"].render_static_site.landing' }), 'render_static_site')
  assert.equal(resourceType({ address: 'data.render_project.orbit' }), 'data.render_project')
  assert.equal(resourceType({ address: 'x.y', type: 'render_postgres' }), 'render_postgres')
})

test('the record holds the provider versions of each lock file and the types of the fixtures', () => {
  assert.deepEqual(versionMismatches(record, locks), [])
  const bumped = structuredClone(record)
  bumped.providers['registry.terraform.io/render-oss/render'].version = '1.9.2'
  assert.deepEqual(versionMismatches(bumped, locks), [
    'registry.terraform.io/render-oss/render is 1.9.2 in the record and 1.9.1 in infra/.terraform.lock.hcl: run node infra/record-provider-schema.mjs',
    'registry.terraform.io/render-oss/render is 1.9.2 in the record and 1.9.1 in infra/staging-database/.terraform.lock.hcl: run node infra/record-provider-schema.mjs',
  ])
  assert.deepEqual(Object.values(record.providers).flatMap(provider => Object.keys(provider.resource_schemas)).sort(), fixtureTypes())
  for (const field of ['source', 'command', 'date']) assert.equal(typeof record[field], 'string', field)
})

const terraformReady = spawnSync('terraform', ['version'], { stdio: 'ignore' }).status === 0 && existsSync(`${root}infra/.terraform`)
const liveSkip = terraformReady || process.env.CI === 'true' ? false : 'needs terraform on the PATH and terraform -chdir=infra init -backend=false'

test('the record equals the live schema of the pinned providers', { skip: liveSkip, timeout: 300_000 }, () => {
  assert.ok(terraformReady, 'CI must run terraform -chdir=infra init -backend=false before this test, with terraform on the PATH')
  const versions = Object.fromEntries(Object.entries(record.providers).map(([source, { version }]) => [source, version]))
  const types = Object.values(record.providers).flatMap(provider => Object.keys(provider.resource_schemas))
  assert.deepEqual(recordProviders(liveProviderSchemas(), types, versions), record.providers)
})
