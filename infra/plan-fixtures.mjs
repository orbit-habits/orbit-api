import { execFileSync } from 'node:child_process'
import { readFileSync } from 'node:fs'

/**
 * The valid `actions` lists of a resource change in `terraform show -json`, from the Change Representation section of
 * https://developer.hashicorp.com/terraform/internals/v1.16.x/json-format
 */
export const validActions = [['no-op'], ['create'], ['read'], ['update'], ['delete'], ['delete', 'create'], ['create', 'delete']]

/** Folders whose JSON is not a saved plan: the failing cases of the checker and the recorded schema. */
export const notPlanFixtures = ['infra/fixtures/plan-conformance/', 'infra/evidence/']

const isObject = value => value !== null && typeof value === 'object' && !Array.isArray(value)

/** The resource type of a change: its `type`, or the address without module prefixes and instance keys. */
export function resourceType({ address, type, mode }) {
  if (typeof type === 'string') return mode === 'data' ? `data.${type}` : type
  let rest = String(address)
  for (let module = /^module\.[^.[]+(\[[^\]]*\])?\./; module.test(rest);) rest = rest.replace(module, '')
  const [first, second] = rest.split('.')
  return first === 'data' ? `data.${second}` : first
}

/** The schema of a resource type in a record, or undefined. */
export function schemaOf(record, type) {
  for (const provider of Object.values(record.providers ?? {})) {
    if (Object.hasOwn(provider.resource_schemas ?? {}, type)) return provider.resource_schemas[type]
  }
  return undefined
}

/**
 * The attributes of a schema block, with each nested block as an attribute of the same nesting. `computed` holds when
 * the attribute or an attribute that holds it is computed, because the plugin framework computes the whole value then.
 */
function attributesOf(block, parentComputed = false) {
  const attributes = {}
  for (const [name, attribute] of Object.entries(block?.attributes ?? {})) {
    const computed = parentComputed || attribute.computed === true
    attributes[name] = { computed, nesting: attribute.nested_type?.nesting_mode, children: attribute.nested_type ? attributesOf(attribute.nested_type, computed) : undefined }
  }
  for (const [name, nested] of Object.entries(block?.block_types ?? {})) {
    attributes[name] = { computed: parentComputed, nesting: nested.nesting_mode, children: attributesOf(nested.block, parentComputed) }
  }
  return attributes
}

/** Each object value of a nested attribute with its path: the object of a single, each element of a list or set, each value of a map. */
function nestedObjects(attribute, value, path) {
  if (value === null || value === undefined || !attribute.children) return []
  if (attribute.nesting === 'single' || attribute.nesting === 'group') return isObject(value) ? [{ path, value, key: undefined }] : []
  if (Array.isArray(value)) return value.map((item, index) => ({ path: `${path}[${index}]`, value: item, key: index })).filter(item => isObject(item.value))
  if (isObject(value) && attribute.nesting === 'map') return Object.entries(value).map(([key, item]) => ({ path: `${path}.${key}`, value: item, key })).filter(item => isObject(item.value))
  return []
}

const join = (path, name) => (path ? `${path}.${name}` : name)

function checkBefore(before, attributes, path, fail) {
  const names = Object.keys(attributes)
  for (const name of names) if (!Object.hasOwn(before, name)) fail(`before.${join(path, name)}`, 3, type => `is missing, ${type} has this attribute`)
  for (const [name, value] of Object.entries(before)) {
    if (!Object.hasOwn(attributes, name)) { fail(`before.${join(path, name)}`, 5, type => `is not an attribute of ${type}`); continue }
    for (const item of nestedObjects(attributes[name], value, join(path, name))) checkBefore(item.value, attributes[name].children, item.path, fail)
  }
}

function checkUnknown(unknown, attributes, path, fail) {
  for (const [name, marker] of Object.entries(unknown)) {
    const where = join(path, name)
    if (!Object.hasOwn(attributes, name)) { fail(`after_unknown.${where}`, 5, type => `is not an attribute of ${type}`); continue }
    if (marker === true && !attributes[name].computed) fail(`after_unknown.${where}`, 6, type => `is unknown, but ${type} does not mark it computed`)
    if (!attributes[name].children || marker === true) continue
    const items = Array.isArray(marker) ? marker.map((item, index) => [`${where}[${index}]`, item]) : isObject(marker) && attributes[name].nesting === 'map'
      ? Object.entries(marker).map(([key, item]) => [`${where}.${key}`, item]) : [[where, marker]]
    for (const [itemPath, item] of items) if (isObject(item)) checkUnknown(item, attributes[name].children, itemPath, fail)
  }
}

function checkAfter(after, unknown, attributes, path, fail) {
  const markers = isObject(unknown) ? unknown : {}
  for (const name of Object.keys(attributes)) {
    if (!Object.hasOwn(after, name) && !Object.hasOwn(markers, name)) fail(join(path, name), 4, () => 'is in neither after nor after_unknown')
  }
  for (const [name, value] of Object.entries(after)) {
    if (!Object.hasOwn(attributes, name)) { fail(`after.${join(path, name)}`, 5, type => `is not an attribute of ${type}`); continue }
    for (const item of nestedObjects(attributes[name], value, join(path, name))) {
      const marker = markers[name]
      const itemMarker = item.key === undefined ? marker : marker?.[item.key]
      checkAfter(item.value, itemMarker, attributes[name].children, item.path, fail)
    }
  }
}

/**
 * Compares each `resource_changes[]` entry of one plan with the recorded provider schema, by the rules of
 * `infra/plan-fixtures.test.mjs`. Each failure names the file, the address, the attribute path and the rule.
 */
export function checkPlan(plan, record, file = 'plan.json') {
  const failures = []
  for (const resource of plan?.resource_changes ?? []) {
    const { address } = resource
    const change = resource.change ?? {}
    const say = message => failures.push(`${file}: ${address}: ${message}`)
    const actions = JSON.stringify(change.actions)
    if (!validActions.some(valid => JSON.stringify(valid) === actions)) say(`actions ${actions} is not a list of the Terraform JSON format (rule 2)`)
    const type = resourceType(resource)
    const schema = schemaOf(record, type)
    if (!schema) { say(`record the schema of ${type} in infra/evidence/ first (rule 1)`); continue }
    const attributes = attributesOf(schema.block)
    const fail = (path, rule, text) => say(`${path} ${text(type)} (rule ${rule})`)
    if (isObject(change.before)) checkBefore(change.before, attributes, '', fail)
    if (isObject(change.after)) checkAfter(change.after, change.after_unknown, attributes, '', fail)
    if (isObject(change.after_unknown)) checkUnknown(change.after_unknown, attributes, '', fail)
  }
  return failures
}

/** Each object that holds a `resource_changes` key, at any depth of a parsed JSON file. */
export function plansIn(value) {
  if (Array.isArray(value)) return value.flatMap(plansIn)
  if (!isObject(value)) return []
  const own = Object.hasOwn(value, 'resource_changes') ? [value] : []
  return [...own, ...Object.entries(value).filter(([key]) => key !== 'resource_changes').flatMap(([, item]) => plansIn(item))]
}

/** Checks every plan of one parsed JSON file. */
export const checkFile = (file, json, record) => plansIn(json).flatMap(plan => checkPlan(plan, record, file))

/** Every tracked JSON file of the repository that holds a plan, found by its content so a new fixture needs no registration. */
export function planFixtureFiles(root) {
  return execFileSync('git', ['ls-files', '-z', '*.json'], { cwd: root, encoding: 'utf8' })
    .split('\0')
    .filter(file => file && !notPlanFixtures.some(folder => file.startsWith(folder)))
    .filter(file => {
      const text = readFileSync(`${root}${file}`, 'utf8')
      return text.includes('"resource_changes"') && plansIn(JSON.parse(text)).length > 0
    })
}

/** The provider versions of a `.terraform.lock.hcl` file, by provider source address. */
export function lockedVersions(lock) {
  return Object.fromEntries([...lock.matchAll(/provider\s+"([^"]+)"\s*\{\s*version\s*=\s*"([^"]+)"/g)].map(([, source, version]) => [source, version]))
}

/** Each provider of the record whose version differs from its version in a lock file, by lock file path. */
export function versionMismatches(record, locks) {
  const failures = []
  for (const [source, { version }] of Object.entries(record.providers ?? {})) {
    for (const [file, lock] of Object.entries(locks)) {
      const locked = lockedVersions(lock)[source]
      if (locked !== undefined && locked !== version) failures.push(`${source} is ${version} in the record and ${locked} in ${file}: run node infra/record-provider-schema.mjs`)
    }
    if (lockedVersions(Object.values(locks)[0] ?? '')[source] === undefined) failures.push(`${source} of the record is not in ${Object.keys(locks)[0]}`)
  }
  return failures
}
