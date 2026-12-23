import { execFileSync } from 'node:child_process'
import { copyFileSync, existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { lockedVersions, plansIn, planFixtureFiles, resourceType } from './plan-fixtures.mjs'

const infra = fileURLToPath(new URL('./', import.meta.url))
const root = fileURLToPath(new URL('../', import.meta.url))
export const recordPath = join(infra, 'evidence', 'terraform-provider-schema.json')

/** Drops the prose of a schema, so the record holds only its shape. */
export function shapeOf(value) {
  if (Array.isArray(value)) return value.map(shapeOf)
  if (value === null || typeof value !== 'object') return value
  return Object.fromEntries(Object.entries(value).filter(([key]) => key !== 'description' && key !== 'description_kind').map(([key, item]) => [key, shapeOf(item)]))
}

/**
 * Runs `terraform providers schema -json` on the providers that `terraform init` installed in `infra/.terraform`.
 * The command needs an initialized backend, and CI initializes `infra` with `-backend=false`, so it runs in a copy that
 * holds only `required_providers` and the lock file, and installs from the local providers with no network.
 * The setup-terraform wrapper of CI adds its own lines around the output, so only the JSON line is read.
 */
export function liveProviderSchemas() {
  const providers = join(infra, '.terraform', 'providers')
  if (!existsSync(providers)) throw new Error('run `terraform -chdir=infra init -backend=false -input=false` first')
  const versions = readFileSync(join(infra, 'versions.tf'), 'utf8')
  const block = /^\s*required_providers\s*\{[\s\S]*?^\s{2}\}/m.exec(versions)?.[0]
  if (!block) throw new Error('infra/versions.tf has no required_providers block')
  const folder = mkdtempSync(join(tmpdir(), 'orbit-provider-schema-'))
  try {
    writeFileSync(join(folder, 'versions.tf'), `terraform {\n${block}\n}\n`)
    copyFileSync(join(infra, '.terraform.lock.hcl'), join(folder, '.terraform.lock.hcl'))
    const terraform = (...args) => execFileSync('terraform', [`-chdir=${folder}`, ...args], { encoding: 'utf8', maxBuffer: 1 << 28, stdio: ['ignore', 'pipe', 'pipe'] })
    terraform('init', '-backend=false', '-input=false', '-no-color', `-plugin-dir=${providers}`)
    const line = terraform('providers', 'schema', '-json').split('\n').find(text => text.startsWith('{"format_version"'))
    if (!line) throw new Error('terraform providers schema -json printed no schema')
    return JSON.parse(line)
  } finally {
    rmSync(folder, { recursive: true, force: true })
  }
}

/** The resource types that the saved plan fixtures use. */
export function fixtureTypes() {
  const types = planFixtureFiles(root).flatMap(file => plansIn(JSON.parse(readFileSync(join(root, file), 'utf8'))))
    .flatMap(plan => plan.resource_changes.map(resourceType))
  return [...new Set(types)].sort()
}

/** The recorded schema of `types` from a live schema, with each provider at its version in the lock file. */
export function recordProviders(live, types, versions) {
  const providers = {}
  for (const [source, provider] of Object.entries(live.provider_schemas)) {
    const own = types.filter(type => Object.hasOwn(provider.resource_schemas ?? {}, type))
    if (own.length === 0) continue
    providers[source] = { version: versions[source], resource_schemas: Object.fromEntries(own.map(type => [type, shapeOf(provider.resource_schemas[type])])) }
  }
  return providers
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const live = liveProviderSchemas()
  const versions = lockedVersions(readFileSync(join(infra, '.terraform.lock.hcl'), 'utf8'))
  const terraformVersion = JSON.parse(execFileSync('terraform', ['version', '-json'], { encoding: 'utf8' })).terraform_version
  const record = {
    source: `terraform providers schema -json of Terraform ${terraformVersion} on the providers of infra/.terraform.lock.hcl, prose (description, description_kind) removed, only the resource types of the saved plan fixtures`,
    command: 'terraform -chdir=infra init -backend=false -input=false && node infra/record-provider-schema.mjs [type...]',
    date: new Date().toISOString().slice(0, 10),
    format_version: live.format_version,
    providers: recordProviders(live, [...new Set([...fixtureTypes(), ...process.argv.slice(2)])].sort(), versions),
  }
  writeFileSync(recordPath, `${JSON.stringify(record, null, 2)}\n`)
  console.log(`Recorded ${Object.values(record.providers).flatMap(provider => Object.keys(provider.resource_schemas)).join(', ')} in ${recordPath}`)
}
