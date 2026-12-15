import { writeFileSync } from "node:fs"
import { join } from "node:path"

const liveImage = `ghcr.io/orbit-habits/orbit-api@sha256:${"a".repeat(64)}`
const liveDeploy = JSON.stringify({ id: "dep-reseed-test", image: { ref: liveImage }, status: "live" })

export function buildJobOptions(steps, stepScript, ageStep, settleStep, names, options = {}) {
  const env = Object.fromEntries(names.map((name, index) => [
    `STEP_${index}`, name === ageStep ? stepScript(name).replace("${{ github.event_name }}", "schedule") : stepScript(name),
  ]))
  const gated = names.map(name => Number(/if: steps\.age\.outputs\.replace == 'true'/.test(steps.find(s => s.name === name).body))).join(" ")
  env.SETTLE = stepScript(settleStep)
  const script = `failed=0; gated=(${gated})
for i in ${Array.from(names.keys()).join(" ")}; do
  if ((gated[i] == 1)) && grep -q '^replace=false$' "$GITHUB_OUTPUT"; then continue; fi
  var="STEP_$i"; if ((failed == 0)) && ! bash -e -c "\${!var}"; then failed=1; fi
done
if ((failed == 1)) && grep -q '^requested=true$' "$GITHUB_OUTPUT" && ! grep -q '^resumed=true$' "$GITHUB_OUTPUT"; then bash -e -c "$SETTLE" || exit 70; fi
exit "$failed"`
  return { ...options, script, env: { ...env, ...options.env } }
}

export function writeMocks(directory, plans, options = {}) {
  const [planPath, callsPath, outputPath, summaryPath, serviceStatePath] = ["plan.json", "calls", "output", "summary", "service-state"].map(f => join(directory, f))
  writeFileSync(join(directory, "plans.json"), JSON.stringify(plans))
  for (const path of [callsPath, outputPath, summaryPath]) writeFileSync(path, "")
  writeFileSync(serviceStatePath, options.serviceState ?? "not_suspended")
  writeFileSync(`${serviceStatePath}.flakes`, String(options.getFailures ?? 0))
  writeFileSync(join(directory, "sleep"), "#!/bin/sh\nexit 0\n", { mode: 0o755 })
  writeFileSync(join(directory, "dotnet"), "#!/usr/bin/env bash\nprintf 'dotnet\\n' >> \"$MOCK_CALLS\"\n", { mode: 0o755 })
  writeFileSync(join(directory, "terraform"), `#!/usr/bin/env node
import { appendFileSync, readFileSync, writeFileSync } from "node:fs"
const args = process.argv.slice(2), command = args[1]
appendFileSync(process.env.MOCK_CALLS, JSON.stringify(args) + "\\n")
if (command === process.env.MOCK_FAILURE) process.exit(42)
if (command === "plan") {
  const plans = JSON.parse(readFileSync(process.env.MOCK_PLANS, "utf8"))
  const targeted = args.includes("-target=render_postgres.staging") && args.includes("-target=render_env_group.staging_database")
  writeFileSync(process.env.MOCK_PLAN, JSON.stringify(process.env.MOCK_UNSAFE === "true" || !targeted ? plans.untargeted : plans.targeted))
} else if (command === "show") process.stdout.write(readFileSync(process.env.MOCK_PLAN, "utf8"))
else if (command === "output") process.stdout.write(args.at(-1) === "staging_external_connection_string" ? process.env.MOCK_DATABASE_URL : "dpg-dasotg8jo6nc73cok6g0-a")
`, { mode: 0o755 })
  writeFileSync(join(directory, "curl"), `#!/usr/bin/env bash
printf 'curl %s\\n' "$*" >> "$MOCK_CALLS"
if [[ "$MOCK_FAILURE" == "curl" ]]; then exit 22; fi
url="\${@: -1}"; output=""; method="GET"
for ((i=1; i<=$#; i++)); do
  if [[ "\${!i}" == "--output" ]]; then j=$((i+1)); output="\${!j}"; fi
  if [[ "\${!i}" == "--request" ]]; then j=$((i+1)); method="\${!j}"; fi
done
case "$url" in
  */suspend|*/resume)
    verb="\${url##*/}"
    if [[ "$MOCK_FAILURE" == "$verb" ]]; then printf '{"message":"service is busy"}' > "$output"; printf '409'
    else
      if [[ "$MOCK_SERVICE_STUCK" != "true" ]]; then
        if [[ "$verb" == "suspend" ]]; then printf 'suspended' > "$MOCK_SERVICE_STATE"; else printf 'not_suspended' > "$MOCK_SERVICE_STATE"; fi
      fi
      : > "$output"; printf '202'
    fi ;;
  */v1/services/srv-reseed-test)
    flakes="$(cat "$MOCK_SERVICE_STATE.flakes" 2>/dev/null || echo 0)"
    if ((flakes > 0)); then printf '%s' $((flakes - 1)) > "$MOCK_SERVICE_STATE.flakes"; exit 22; fi
    printf '{"id":"srv-reseed-test","name":"%s","suspended":"%s","suspenders":[],"type":"web_service"}' "\${MOCK_SERVICE_NAME:-orbit-api-staging}" "$(cat "$MOCK_SERVICE_STATE")" ;;
  */v1/services/srv-reseed-test/deploys)
    if [[ "$method" == "POST" ]]; then printf '%s' '${liveDeploy}' > "$output"; printf '201'; else printf '[%s]' '{"deploy":${liveDeploy}}'; fi ;;
  */v1/services/srv-reseed-test/deploys/dep-reseed-test) printf '%s' '{"id":"dep-reseed-test","status":"live"}' ;;
  *) printf '%s' "$MOCK_POSTGRES" ;;
esac
`, { mode: 0o755 })
  writeFileSync(join(directory, "connection.mjs"), `export function requireConnection(args) {
  if (!process.env.PGHOST || !process.env.PGDATABASE || process.env.PGDATABASE.includes("://")) process.exit(45)
  const expected = JSON.parse(process.env.MOCK_CONNECTION)
  for (const [key, value] of Object.entries(expected)) if (process.env[key] !== value) process.exit(45)
  if (args.some(arg => arg.includes("://") || arg.includes(expected.PGPASSWORD))) process.exit(45)
  const dbname = args.indexOf("--dbname"); if (dbname >= 0 && args[dbname + 1] !== expected.PGDATABASE) process.exit(45)
}\n`)
  writeFileSync(join(directory, "psql"), `#!/usr/bin/env node
import { appendFileSync } from "node:fs"
import { requireConnection } from "./connection.mjs"
requireConnection(process.argv.slice(2)); let input = "", exported = false
process.stdin.setEncoding("utf8")
process.stdin.on("data", chunk => {
  input += chunk
  if (!exported && input.includes("SELECT pg_export_snapshot();")) {
    exported = true; if (process.env.MOCK_FAILURE === "snapshot") process.exit(43); process.stdout.write("00000003-0000001B-1\\n")
  }
})
process.stdin.on("end", () => {
  appendFileSync(process.env.MOCK_CALLS, JSON.stringify({command: "psql", input}) + "\\n")
  if (process.env.MOCK_FAILURE === (exported ? "source counts" : "destination counts")) process.exit(43)
  process.stdout.write(process.env.MOCK_COUNTS)
})
`, { mode: 0o755 })
  for (const command of ["pg_dump", "pg_restore"]) writeFileSync(join(directory, command), `#!/usr/bin/env node
import { appendFileSync, existsSync, writeFileSync } from "node:fs"
import { requireConnection } from "./connection.mjs"
const args = process.argv.slice(2), name = ${JSON.stringify(command)}
const operation = name === "pg_dump" ? "dump" : args.includes("--list") ? "archive" : "restore"
if (operation !== "archive") requireConnection(args)
if (operation === "restore" && !args.includes("--dbname")) process.exit(45)
appendFileSync(process.env.MOCK_CALLS, JSON.stringify({command: name, args}) + "\\n")
if (process.env.MOCK_FAILURE === operation) process.exit(43)
if (operation === "dump") writeFileSync(args.find(arg => arg.startsWith("--file=")).slice(7), "custom archive double")
else if (!existsSync(args.at(-1))) process.exit(44)
`, { mode: 0o755 })
  return { planPath, callsPath, outputPath, summaryPath, serviceStatePath }
}
