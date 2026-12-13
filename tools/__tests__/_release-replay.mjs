import assert from "node:assert/strict"
import { spawnSync } from "node:child_process"
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { parseArgs } from "node:util"

const releaseHosts = new Set(["api.useorbit.org", "api-staging.useorbit.org"])
const shQuote = value => `'${String(value).replaceAll("'", "'\\''")}'`
const [readJson, writeJson] = [path => JSON.parse(readFileSync(path, "utf8")), (path, value) => writeFileSync(path, JSON.stringify(value))]
const updateState = (statePath, fn) => { const s = readJson(statePath); const out = fn(s); writeJson(statePath, s); return out }

function swapPayload(path, method, first, { sha, oldSha, variant, stripeVersion: v }) {
  const commit = first && variant === "old-commit" ? oldSha : sha
  if (path === "/health") return [200, { status: "Healthy", commit }]
  if (path === "/health/stripe") return first && variant === "missing-stripe" ? [404, "Not Found"] : [200, { status: "Healthy", commit, checks: [{ name: "stripe-webhook-version", status: "Healthy", description: "stripe", data: { libraryApiVersion: v, endpointApiVersions: [v] } }] }]
  if (path === "/api/auth/verify-code") return [200, { token: "smoke-token" }]
  if (path === "/api/config") return [200, { features: { orbit_guided_flows: { enabled: true, planRequirement: null } } }]
  if (path === "/api/habits" && method === "POST") return [200, { id: "00000000-0000-0000-0000-000000000001" }]
  return [200, path === "/api/habits/count" ? { count: 0 } : {}]
}
export function resolveRequest(statePath, config, { tool, method, url, timeout }) {
  return updateState(statePath, state => {
    if (config.responses) {
      const entry = config.responses[Math.min(state.calls.length, config.responses.length - 1)]
      state.calls.push({ url, timeout, start: state.elapsed })
      return entry.transport ? { transport: true } : { http: entry.http ?? 200, body: entry.raw ?? JSON.stringify(entry.body) }
    }
    const [parsed, { swap }] = [URL.canParse(url) ? new URL(url) : null, config]
    if (parsed && tool === "curl" && method === "GET" && parsed.origin === "https://api.render.com"
      && parsed.pathname === `/v1/services/${swap.serviceId}/deploys` && parsed.searchParams.get("status") === "live") {
      state.calls.push({ tool, method, url: parsed.href, host: parsed.hostname, path: parsed.pathname, start: state.elapsed, http: 200 })
      return { http: 200, body: JSON.stringify([{ deploy: { image: { ref: swap.imageRef } } }]) }
    }
    if (!parsed || !releaseHosts.has(parsed.hostname)) { state.unexpected.push(url); return { unexpected: true, http: 599, body: "" } }
    const count = (state.seen[parsed.href] = (state.seen[parsed.href] ?? 0) + 1)
    const [http, payload] = swapPayload(parsed.pathname, method, count === 1, swap)
    state.calls.push({ tool, method, url: parsed.href, host: parsed.hostname, path: parsed.pathname, timeout, start: state.elapsed, http, commit: payload?.commit })
    return { http, body: typeof payload === "string" ? payload : JSON.stringify(payload) }
  })
}

export function installPreload(statePath, configPath) {
  const config = readJson(configPath)
  Object.defineProperty(globalThis, "performance", { value: { now: () => readJson(statePath).elapsed } })
  globalThis.setTimeout = (cb, delay = 0) => { updateState(statePath, s => { s.waits.push(delay); s.elapsed += delay }); queueMicrotask(cb) }
  const nativeTimeout = AbortSignal.timeout.bind(AbortSignal)
  let requestLimit
  AbortSignal.timeout = delay => ((requestLimit = delay), nativeTimeout(delay))
  globalThis.fetch = async (input, init) => {
    const [url, method] = [String(input?.url ?? input), (init?.method ?? input?.method ?? "GET").toUpperCase()]
    const answer = resolveRequest(statePath, config, { tool: "fetch", method, url, timeout: requestLimit })
    requestLimit = undefined
    if (answer.transport) throw new Error("private transport details")
    if (answer.unexpected) throw new Error(`Unexpected fetch URL: ${url}`)
    return new Response(answer.body, { status: answer.http })
  }
}

const curlOpts = { request: { type: "string", short: "X" }, output: { type: "string", short: "o" }, "write-out": { type: "string", short: "w" }, "data-urlencode": { type: "string", multiple: true }, data: { type: "string", short: "d", multiple: true }, retry: { type: "string" }, "retry-delay": { type: "string" }, "retry-max-time": { type: "string" }, "connect-timeout": { type: "string" }, "max-time": { type: "string" }, header: { type: "string", short: "H", multiple: true }, "user-agent": { type: "string", short: "A" }, "dump-header": { type: "string", short: "D" }, get: { type: "boolean", short: "G" }, fail: { type: "boolean", short: "f" }, "fail-with-body": { type: "boolean" } }
const ghOpts = { method: { type: "string", short: "X" }, input: { type: "string" }, jq: { type: "string", short: "q" }, field: { type: "string", short: "F", multiple: true }, "raw-field": { type: "string", short: "f", multiple: true }, header: { type: "string", short: "H", multiple: true } }

export function runFakeCli(statePath, configPath, command, args) {
  const config = readJson(configPath)
  if (command === "sleep") return updateState(statePath, s => { const ms = Math.max(0, Number(args[0]) || 0) * 1000; s.waits.push(ms); s.elapsed += ms })
  if (command === "gh") {
    const { values, positionals } = parseArgs({ args: args.slice(1), strict: false, options: ghOpts })
    if (args[0] === "api" && /^repos\/[^/]+\/[^/]+\/(?:deployments(?:\/\d+\/statuses)?|statuses\/[a-f0-9]{40})$/.test(positionals[0] ?? "")) {
      const input = values.input ? readFileSync(0, "utf8") : ""
      updateState(statePath, s => s.gh.push({ args, input, start: s.elapsed }))
      return process.stdout.write(values.jq ? "1" : '{"id":1}')
    }
    updateState(statePath, s => s.unexpected.push(`gh ${args.join(" ")}`))
    process.exit(99)
  }
  const { values, positionals } = parseArgs({ args, strict: false, options: curlOpts })
  const [rawUrl, data] = [positionals[0], [...(values["data-urlencode"] ?? []), ...(values.data ?? [])]]
  const target = rawUrl && values.get && data.length ? `${rawUrl}${rawUrl.includes("?") ? "&" : "?"}${data.join("&")}` : rawUrl ?? ""
  const method = (values.request ?? (data.length && !values.get ? "POST" : "GET")).toUpperCase()
  const answer = resolveRequest(statePath, config, { tool: "curl", method, url: target })
  if (answer.unexpected || answer.transport) process.exit(answer.unexpected ? 99 : 22)
  const fail = Boolean(values.fail || values["fail-with-body"])
  const payload = !values.output && fail && !values["fail-with-body"] && answer.http >= 400 ? "" : answer.body
  if (values.output) writeFileSync(values.output, payload); else process.stdout.write(payload)
  if (values["write-out"]) process.stdout.write(values["write-out"].replaceAll("%{http_code}", String(answer.http)))
  if (fail && answer.http >= 400) process.exit(22)
}

export function withReplaySandbox({ cwd, responses, swap, env: baseEnv = {} }, callback) {
  const directory = mkdtempSync(join(tmpdir(), "orbit-release-replay-"))
  const [statePath, configPath, preloadPath, cliPath, outputPath, summaryPath] = ["state.json", "config.json", "preload.mjs", "cli.mjs", "output", "summary"].map(f => join(directory, f))
  for (const file of [outputPath, summaryPath]) writeFileSync(file, "")
  writeJson(statePath, { elapsed: 0, calls: [], waits: [], seen: {}, gh: [], unexpected: [] })
  writeJson(configPath, { responses, swap })
  writeFileSync(preloadPath, `import { installPreload } from ${JSON.stringify(import.meta.url)}\ninstallPreload(${JSON.stringify(statePath)}, ${JSON.stringify(configPath)})\n`)
  writeFileSync(cliPath, `import { runFakeCli } from ${JSON.stringify(import.meta.url)}\nrunFakeCli(${JSON.stringify(statePath)}, ${JSON.stringify(configPath)}, process.argv[2], process.argv.slice(3))\n`)
  writeFileSync(join(directory, "node"), `#!/bin/sh\nexec ${shQuote(process.execPath)} --import ${shQuote(preloadPath)} "$@"\n`, { mode: 0o755 })
  for (const tool of ["curl", "gh", "sleep"]) writeFileSync(join(directory, tool), `#!/bin/sh\nexec ${shQuote(process.execPath)} ${shQuote(cliPath)} ${tool} "$@"\n`, { mode: 0o755 })
  try {
    const runStep = (script, stepEnv = {}) => {
      const res = spawnSync("bash", ["-eo", "pipefail", "-c", script], { cwd, encoding: "utf8", timeout: 10_000, env: { ...process.env, PATH: `${directory}:${process.env.PATH}`, GITHUB_OUTPUT: outputPath, GITHUB_STEP_SUMMARY: summaryPath, ...baseEnv, ...stepEnv } })
      assert.ifError(res.error)
      return res
    }
    return callback({ runStep, readState: () => readJson(statePath) })
  } finally { rmSync(directory, { recursive: true, force: true }) }
}
export const replayCommand = (script, options) => withReplaySandbox(options, ({ runStep, readState }) => ({ ...runStep(script), ...readState() }))
