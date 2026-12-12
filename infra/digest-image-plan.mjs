const isObject = value => value !== null && typeof value === "object" && !Array.isArray(value)

const hasUnknown = value => value === true ||
  (isObject(value) && Object.values(value).some(hasUnknown))

/** Names of the top-level attributes whose planned value or computed marker differs from the live value. */
export function changedAttributes(change) {
  const before = change.before ?? {}
  const after = change.after ?? {}
  const unknown = change.after_unknown ?? {}
  const names = new Set([...Object.keys(before), ...Object.keys(after), ...Object.keys(unknown)])
  return [...names].filter(name =>
    JSON.stringify(before[name]) !== JSON.stringify(after[name]) || hasUnknown(unknown[name]))
    .sort((left, right) => left.localeCompare(right))
}

const digestHex = digest => typeof digest === "string" && /^sha256:[0-9a-f]+$/.test(digest) ? digest.slice(7) : null

/**
 * Render provider v1.9.1 reads a digest deploy back as `image_url = <repository>@sha256` plus a computed `tag`,
 * while the configuration holds the bare repository and no tag
 * (https://developer.hashicorp.com/terraform/internals/json-format). The read-back is the same image, so this
 * removes only that shape: the suffix when the repository and the digest are equal, and the tag the provider fills.
 * Any other difference stays in the returned change.
 */
function isDigestReadBack(before, after, unknown) {
  const live = before?.runtime_source?.image
  const planned = after?.runtime_source?.image
  if (!isObject(live) || !isObject(planned)) return false
  const hex = digestHex(planned.digest)
  if (hex === null || live.digest !== planned.digest || typeof planned.image_url !== "string") return false
  const suffix = [`${planned.image_url}@sha256`, `${planned.image_url}@${planned.digest}`]
  if (!suffix.includes(live.image_url)) return false
  const plannedTagUnknown = unknown?.runtime_source?.image?.tag === true
  if (!plannedTagUnknown && planned.tag !== null && planned.tag !== undefined) return false
  return true
}

/**
 * Top-level attributes of `render_web_service` in the pinned provider that are Computed with no default and no plan
 * modifier. On each update, the plugin framework marks such an attribute unknown when its configuration is null
 * (https://developer.hashicorp.com/terraform/plugin/framework/resources/plan-modification). The set equals the
 * markers of the provider plan in `fixtures/web-digest-readback.json`.
 */
const frameworkUnknowns = new Set([
  "active_custom_domains", "log_stream_override", "max_shutdown_delay_seconds", "notification_override",
  "num_instances", "previews", "pull_request_previews_enabled", "root_directory", "slug",
])

/**
 * Returns the change of a resource with the digest read-back and its framework unknowns removed. An update that has
 * no other difference becomes a `no-op`, so a guard that blocks each update passes it.
 */
export function settleDigestImage(change) {
  if (!isObject(change) || JSON.stringify(change.actions) !== '["update"]' || !isObject(change.before) || !isObject(change.after)) return change
  if (!isDigestReadBack(change.before, change.after, change.after_unknown)) return change
  const markers = new Set(Object.keys(change.after_unknown ?? {}).filter(name =>
    frameworkUnknowns.has(name) && change.after_unknown[name] === true && !Object.hasOwn(change.after, name)))
  const drop = object => Object.fromEntries(Object.entries(object ?? {}).filter(([name]) => !markers.has(name)))
  const strip = ({ tag, ...image }) => image
  const before = { ...drop(change.before), runtime_source: { ...change.before.runtime_source, image: { ...strip(change.before.runtime_source.image), image_url: change.after.runtime_source.image.image_url } } }
  const after = { ...change.after, runtime_source: { ...change.after.runtime_source, image: strip(change.after.runtime_source.image) } }
  const { tag, ...unknownImage } = change.after_unknown?.runtime_source?.image ?? {}
  const unknown = { ...drop(change.after_unknown), runtime_source: { ...change.after_unknown?.runtime_source, image: unknownImage } }
  const settled = { ...change, before, after, after_unknown: unknown }
  return changedAttributes(settled).length === 0 ? { ...settled, actions: ["no-op"] } : settled
}
