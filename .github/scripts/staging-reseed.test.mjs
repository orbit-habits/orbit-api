import assert from "node:assert/strict"
import { existsSync, mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join, resolve } from "node:path"
import { spawnSync } from "node:child_process"
import { test } from "node:test"

const root = resolve(import.meta.dirname, "../..")
const workflow = readFileSync(join(root, ".github/workflows/staging-reseed.yml"), "utf8")
const plans = JSON.parse(readFileSync(join(import.meta.dirname, "staging-reseed-plans.json"), "utf8"))
const steps = [...workflow.matchAll(/^      - name: (.+)\n([\s\S]*?)(?=^      - |$(?![\s\S]))/gm)]
  .map(([, name, body]) => ({ name, body }))
const renderKey = ["rnd", "test", "key"].join("-")
const databaseId = "dpg-dasotg8jo6nc73cok6g0-a"
const defaultPostgres = { id: databaseId, createdAt: "2026-11-20T18:26:00Z", expiresAt: "2026-12-20T18:26:00Z" }
const defaultPassword = ["carry", "test", "secret"].join("-")
const fixtureUser = ["carry", "user"].join("@")
const fixturePassword = ["p", "@", "ss", ":", "word", "/", "test"].join("")
const fixtureDatabase = ["orbit", "staging"].join("/")
const defaultConnection = {
  url: `postgresql://${encodeURIComponent("orbit_staging")}:${encodeURIComponent(defaultPassword)}@staging.example/${encodeURIComponent("orbit_staging")}`,
  env: { PGHOST: "staging.example", PGPORT: "5432", PGUSER: "orbit_staging",
    PGPASSWORD: defaultPassword, PGDATABASE: "orbit_staging", PGSSLMODE: "require", PGCONNECT_TIMEOUT: "30" },
}
const encodedConnection = {
  url: `postgres://${encodeURIComponent(fixtureUser)}:${encodeURIComponent(fixturePassword)}@db-carry.example:6543/${encodeURIComponent(fixtureDatabase)}?sslmode=verify-full`,
  env: { PGHOST: "db-carry.example", PGPORT: "6543", PGUSER: fixtureUser,
    PGPASSWORD: fixturePassword, PGDATABASE: fixtureDatabase, PGSSLMODE: "verify-full", PGCONNECT_TIMEOUT: "30" },
}

function stepScript(name) {
  const step = steps.find(candidate => candidate.name === name)
  assert.ok(step, `Workflow step exists: ${name}`)
  const run = step.body.match(/^        run: \|\n([\s\S]*)/m)
  const script = run ? run[1].replace(/^          /gm, "") : step.body.match(/^        run: (.+)$/m)?.[1]
  assert.ok(script, `Workflow step has a shell command: ${name}`)
  return script
}

function runStep(t, name, options = {}) {
  const step = steps.find(candidate => candidate.name === name)
  const script = stepScript(name)
  const directory = mkdtempSync(join(tmpdir(), "orbit-reseed-test-"))
  t.after(() => rmSync(directory, { recursive: true, force: true }))
  const planPath = join(directory, "plan.json")
  const callsPath = join(directory, "calls")
  const outputPath = join(directory, "output")
  const summaryPath = join(directory, "summary")
  writeFileSync(join(directory, "plans.json"), JSON.stringify(plans))
  writeFileSync(callsPath, "")
  writeFileSync(outputPath, "")
  writeFileSync(summaryPath, "")
  writeFileSync(join(directory, "terraform"), `#!/usr/bin/env node
import { appendFileSync, readFileSync, writeFileSync } from "node:fs"
const args = process.argv.slice(2)
const command = args[1]
appendFileSync(process.env.MOCK_CALLS, JSON.stringify(args) + "\\n")
if (command === process.env.MOCK_FAILURE) process.exit(42)
if (command === "plan") {
  const plans = JSON.parse(readFileSync(process.env.MOCK_PLANS, "utf8"))
  const targeted = args.includes("-target=render_postgres.staging") && args.includes("-target=render_env_group.staging_database")
  const plan = process.env.MOCK_UNSAFE === "true" ? plans.untargeted : targeted ? plans.targeted : plans.untargeted
  writeFileSync(process.env.MOCK_PLAN, JSON.stringify(plan))
} else if (command === "show") {
  process.stdout.write(readFileSync(process.env.MOCK_PLAN, "utf8"))
} else if (command === "output") {
  process.stdout.write(args.at(-1) === "staging_external_connection_string"
    ? process.env.MOCK_DATABASE_URL
    : "dpg-dasotg8jo6nc73cok6g0-a")
}
`, { mode: 0o755 })
  writeFileSync(join(directory, "curl"), `#!/usr/bin/env bash
printf 'curl %s\\n' "$*" >> "$MOCK_CALLS"
if [[ "$MOCK_FAILURE" == "curl" ]]; then exit 22; fi
url="\${@: -1}"
output=""
for ((i=1; i<=$#; i++)); do
  if [[ "\${!i}" == "--output" ]]; then j=$((i+1)); output="\${!j}"; fi
done
case "$url" in
  */suspend|*/resume)
    verb="\${url##*/}"
    if [[ "$MOCK_FAILURE" == "$verb" ]]; then
      printf '{"message":"service is busy"}' > "$output"
      printf '409'
    else
      if [[ "$MOCK_SERVICE_STUCK" != "true" ]]; then
        if [[ "$verb" == "suspend" ]]; then printf 'suspended' > "$MOCK_SERVICE_STATE"; else printf 'not_suspended' > "$MOCK_SERVICE_STATE"; fi
      fi
      : > "$output"
      printf '202'
    fi ;;
  */v1/services/srv-reseed-test)
    printf '{"id":"srv-reseed-test","suspended":"%s"}' "$(cat "$MOCK_SERVICE_STATE")" ;;
  *) printf '%s' "$MOCK_POSTGRES" ;;
esac
`, { mode: 0o755 })
  writeFileSync(join(directory, "sleep"), "#!/bin/sh\nexit 0\n", { mode: 0o755 })
  writeFileSync(join(directory, "service-state"), options.serviceState ?? "not_suspended")
  writeFileSync(join(directory, "dotnet"), "#!/usr/bin/env bash\nprintf 'dotnet\\n' >> \"$MOCK_CALLS\"\n", { mode: 0o755 })
  writeFileSync(join(directory, "connection.mjs"), `
export function requireConnection(args) {
  if (!process.env.PGHOST || !process.env.PGDATABASE || process.env.PGDATABASE.includes("://")) {
    console.error("PostgreSQL client requires an explicit host and database")
    process.exit(45)
  }
  const expected = JSON.parse(process.env.MOCK_CONNECTION)
  for (const [key, value] of Object.entries(expected)) {
    if (process.env[key] !== value) {
      console.error("PostgreSQL client has incorrect " + key)
      process.exit(45)
    }
  }
  if (args.some(arg => arg.includes("://") || arg.includes(expected.PGPASSWORD))) {
    console.error("PostgreSQL client credentials must stay out of arguments")
    process.exit(45)
  }
  const dbname = args.indexOf("--dbname")
  if (dbname >= 0 && args[dbname + 1] !== expected.PGDATABASE) process.exit(45)
}
`)
  writeFileSync(join(directory, "psql"), `#!/usr/bin/env node
import { appendFileSync } from "node:fs"
import { requireConnection } from "./connection.mjs"
requireConnection(process.argv.slice(2))
let input = "", exported = false
process.stdin.setEncoding("utf8")
process.stdin.on("data", chunk => {
  input += chunk
  if (!exported && input.includes("SELECT pg_export_snapshot();")) {
    exported = true
    if (process.env.MOCK_FAILURE === "snapshot") process.exit(43)
    process.stdout.write("00000003-0000001B-1\\n")
  }
})
process.stdin.on("end", () => {
  appendFileSync(process.env.MOCK_CALLS, JSON.stringify({command: "psql", input}) + "\\n")
  if (process.env.MOCK_FAILURE === (exported ? "source counts" : "destination counts")) process.exit(43)
  process.stdout.write(process.env.MOCK_COUNTS)
})
`, { mode: 0o755 })
  for (const command of ["pg_dump", "pg_restore"]) {
    writeFileSync(join(directory, command), `#!/usr/bin/env node
import { appendFileSync, existsSync, writeFileSync } from "node:fs"
import { requireConnection } from "./connection.mjs"
const args = process.argv.slice(2)
const operation = ${JSON.stringify(command)} === "pg_dump" ? "dump" : args.includes("--list") ? "archive" : "restore"
if (operation !== "archive") requireConnection(args)
if (operation === "restore" && !args.includes("--dbname")) process.exit(45)
appendFileSync(process.env.MOCK_CALLS, JSON.stringify({command: ${JSON.stringify(command)}, args}) + "\\n")
if (process.env.MOCK_FAILURE === operation) process.exit(43)
if (operation === "dump") {
  writeFileSync(args.find(arg => arg.startsWith("--file=")).slice(7), "custom archive double")
} else if (!existsSync(args.at(-1))) process.exit(44)
`, { mode: 0o755 })
  }
  const scriptPath = join(directory, "step.sh")
  writeFileSync(scriptPath, [options.script ?? script, ...(options.then ?? []).map(stepScript)].join("\n"))
  const bashEnv = workflow.match(/^      BASH_ENV: (.+)$/m)?.[1]
  const stepName = step.body.match(/^          STAGING_RESEED_STEP: (.+)$/m)?.[1]
  const env = {
    ...process.env,
    PATH: `${directory}:${process.env.PATH}`,
    GITHUB_OUTPUT: outputPath,
    GITHUB_STEP_SUMMARY: summaryPath,
    RENDER_API_KEY: renderKey,
    MOCK_POSTGRES: JSON.stringify(options.postgres ?? defaultPostgres),
    MOCK_CALLS: callsPath,
    MOCK_PLAN: planPath,
    MOCK_PLANS: join(directory, "plans.json"),
    MOCK_FAILURE: options.failure ?? "",
    MOCK_SERVICE_STATE: join(directory, "service-state"),
    MOCK_SERVICE_STUCK: String(options.stuck ?? false),
    STAGING_SERVICE_ATTEMPTS: "3",
    TF_VAR_staging_api_service_id: "srv-reseed-test",
    STAGING_APPLY_MARKER: join(directory, "apply-started"),
    ...options.env,
    MOCK_UNSAFE: String(options.unsafe ?? false),
    MOCK_DATABASE_URL: (options.connection ?? defaultConnection).url,
    MOCK_CONNECTION: JSON.stringify((options.connection ?? defaultConnection).env),
    MOCK_COUNTS: options.counts ?? '["public", "Users", 4]\n["public", "Habits", 12]\n["public", "EmptyTable", 0]\n["public", "__EFMigrationsHistory", 7]\n',
    STAGING_CARRY_DIRECTORY: options.carryDirectory ?? join(directory, "carry"),
  }
  delete env.BASH_ENV
  delete env.POSTGRES_ID
  delete env.STAGING_RESEED_STEP
  for (const key of Object.keys(defaultConnection.env)) delete env[key]
  if (bashEnv) env.BASH_ENV = bashEnv.replace("${{ github.workspace }}", root)
  if (/^          POSTGRES_ID: /m.test(step.body)) env.POSTGRES_ID = options.postgresId ?? databaseId
  if (stepName) env.STAGING_RESEED_STEP = stepName
  const result = spawnSync("bash", ["-e", scriptPath], { cwd: root, env, encoding: "utf8" })
  return { ...result, calls: readFileSync(callsPath, "utf8"), output: readFileSync(outputPath, "utf8"),
    summary: readFileSync(summaryPath, "utf8"), carryDirectory: env.STAGING_CARRY_DIRECTORY }
}

const replaceStep = "Replace staging database and refresh its API connection"
const ageStep = "Read staging database age"
const expiryStep = "Record replacement staging database expiry"

for (const [label, postgres, expires, replace] of [
  ["a young free database", { id: databaseId, createdAt: new Date().toISOString(), expiresAt: "2099-01-01T00:00:00Z" },
    "2099-01-01T00:00:00Z", "false"],
  ["a free database at the replacement age", { id: databaseId, createdAt: "2000-01-01T00:00:00Z", expiresAt: "2000-01-31T00:00:00Z" },
    "2000-01-31T00:00:00Z", "true"],
  ["a database without an expiry", { id: databaseId, createdAt: new Date().toISOString() }, "none", "false"],
]) {
  test(`database age step records createdAt and expiresAt for ${label}`, t => {
    const script = stepScript(ageStep).replace("${{ github.event_name }}", "schedule")
    const result = runStep(t, ageStep, { script, postgres })
    assert.equal(result.status, 0, result.stderr)
    const line = `Staging database ${databaseId} createdAt ${postgres.createdAt} expiresAt ${expires}\n`
    assert.equal(result.summary, line)
    assert.ok(result.stdout.includes(line))
    assert.equal(result.output, `database_id=${databaseId}\nreplace=${replace}\n`)
    assert.match(result.calls, new RegExp(`curl .*https://api.render.com/v1/postgres/${databaseId}`))
    assert.ok(!(result.stdout + result.stderr + result.summary).includes(renderKey))
  })
}

test("database age step stops when Render returns another database", t => {
  const script = stepScript(ageStep).replace("${{ github.event_name }}", "schedule")
  const result = runStep(t, ageStep, { script, postgres: { id: "dpg-other", createdAt: "2000-01-01T00:00:00Z" } })
  assert.notEqual(result.status, 0)
  assert.equal(result.summary, "")
  assert.match(result.stderr, /Read staging database age/)
})

test("replacement targets only the database and its environment group, leaving the link untouched", t => {
  const result = runStep(t, replaceStep)
  assert.equal(result.status, 0, result.stderr || "The plan guard rejected an untargeted replacement")
  assert.match(result.calls, /"apply"/)
  assert.doesNotMatch(result.calls, /curl /)
  assert.equal(result.output, `database_id=${databaseId}\n`)
})

test("a Render lookup failure cannot abort restore, migrations or seed after replacement", t => {
  const recovery = [replaceStep, "Restore and verify staging data",
    "Apply migrations to the replacement database", "Seed the owner account"]
  for (const options of [
    { failure: "curl" },
    { postgres: { id: databaseId, createdAt: null } },
    { postgres: { id: "dpg-other", createdAt: defaultPostgres.createdAt } },
  ]) {
    const result = runStep(t, "Back up staging data", { ...options, then: recovery })
    assert.equal(result.status, 0, result.stderr)
    assert.equal(result.calls.match(/^dotnet$/gm)?.length, 2)
  }
})

test("replacement expiry step records createdAt and expiresAt after recovery", t => {
  const result = runStep(t, expiryStep)
  assert.equal(result.status, 0, result.stderr)
  const line = `Replacement staging database ${databaseId} createdAt ${defaultPostgres.createdAt} expiresAt ${defaultPostgres.expiresAt}\n`
  assert.equal(result.summary, line)
  assert.ok(result.stdout.includes(line))
  assert.match(result.calls, new RegExp(`curl .*https://api.render.com/v1/postgres/${databaseId}`))
  assert.ok(!(result.stdout + result.stderr + result.summary).includes(renderKey))
})

test("replacement expiry step records none when the replacement database has no expiry", t => {
  const result = runStep(t, expiryStep, { postgres: { id: databaseId, createdAt: defaultPostgres.createdAt } })
  assert.equal(result.status, 0, result.stderr)
  const line = `Replacement staging database ${databaseId} createdAt ${defaultPostgres.createdAt} expiresAt none\n`
  assert.equal(result.summary, line)
  assert.ok(result.stdout.includes(line))
})

test("replacement expiry step stops when Render fails or returns another database", t => {
  for (const options of [
    { failure: "curl" },
    { postgres: { id: databaseId, createdAt: null } },
    { postgres: { id: "dpg-other", createdAt: defaultPostgres.createdAt } },
  ]) {
    const result = runStep(t, expiryStep, options)
    assert.notEqual(result.status, 0)
    assert.equal(result.summary, "")
    assert.match(result.stderr, /Record replacement staging database expiry/)
  }
})

test("data carry brackets replacement and verifies before migrations", () => {
  const names = steps.map(step => step.name)
  const backup = names.indexOf("Back up staging data")
  const replace = names.indexOf(replaceStep)
  const restore = names.indexOf("Restore and verify staging data")
  const migrate = names.indexOf("Apply migrations to the replacement database")
  const deploy = names.indexOf("Deploy the staging API and wait for that deploy")
  const seed = names.indexOf("Seed the owner account")
  const seedCleanup = names.indexOf("Restore operator access after the owner seed")
  const expiry = names.indexOf(expiryStep)
  const cleanup = names.indexOf("Delete local staging data")
  assert.ok(backup >= 0 && backup < replace, "Capture must succeed before replacement")
  assert.ok(restore > replace && restore < migrate, "Verify before migrations can change counts")
  assert.ok(deploy > migrate && seed > deploy && seedCleanup > seed)
  assert.equal(expiry, cleanup - 1, "Record replacement expiry immediately before deleting local carry data")
  assert.ok(expiry > seedCleanup, "Replacement expiry lookup must follow restore, migrations, deploy and seed")
  for (const name of ["Back up staging data", replaceStep, "Restore and verify staging data"]) {
    assert.match(steps.find(step => step.name === name).body, /^        if: steps.age.outputs.replace == 'true'$/m)
  }
  const expiryBody = steps.find(step => step.name === expiryStep).body
  assert.match(expiryBody, /^        if: always\(\) && steps\.replace\.outputs\.database_id != ''$/m)
  assert.match(expiryBody, /^          POSTGRES_ID: \$\{\{ steps\.replace\.outputs\.database_id \}\}$/m)
  assert.match(steps.find(step => step.name === "Delete local staging data").body, /^        if: always\(\)$/m)
  assert.doesNotMatch(workflow, /upload-artifact/)
})

test("data carry restores the archive and verifies every table in the shared snapshot", t => {
  const backup = runStep(t, "Back up staging data")
  assert.equal(backup.status, 0, backup.stderr)
  assert.ok(existsSync(join(backup.carryDirectory, "ready")))
  assert.equal(statSync(join(backup.carryDirectory, "database.dump")).mode & 0o777, 0o600)
  assert.match(backup.calls, /--format=custom/)
  assert.match(backup.calls, /--snapshot=00000003-0000001B-1/)
  assert.match(backup.calls, /REPEATABLE READ READ ONLY/)
  assert.match(backup.calls, /pg_catalog.pg_tables/)
  assert.match(backup.calls, /json_build_array/)
  const restore = runStep(t, "Restore and verify staging data", { carryDirectory: backup.carryDirectory,
    counts: '["public", "Habits", 12]\n["public", "EmptyTable", 0]\n["public", "__EFMigrationsHistory", 7]\n["public", "Users", 4]\n' })
  assert.equal(restore.status, 0, restore.stderr)
  assert.match(restore.stdout, /Verified staging data row counts for all 4 tables/)
  assert.match(restore.calls, /--exit-on-error/)
  assert.match(restore.calls, /--single-transaction/)
  for (const result of [backup, restore]) {
    assert.ok(!(result.stdout + result.stderr).includes(defaultPassword))
    assert.doesNotMatch(result.stdout + result.stderr, /postgresql:\/\//)
  }
})

test("successful data carry reaches migrations only after replacement and count verification", t => {
  const result = runStep(t, "Back up staging data", { then: [replaceStep,
    "Restore and verify staging data", "Apply migrations to the replacement database"] })
  assert.equal(result.status, 0, result.stderr)
  const calls = result.calls.split("\n").filter(Boolean)
  const dump = calls.findIndex(line => line.includes('"command":"pg_dump"'))
  const apply = calls.findIndex(line => line.includes('"apply"'))
  const restore = calls.findIndex(line => line.includes('"--single-transaction"'))
  const verify = calls.findLastIndex(line => line.includes('"command":"psql"'))
  const migrate = calls.indexOf("dotnet")
  assert.ok(dump >= 0 && apply > dump && restore > apply && verify > restore && migrate > verify)
})

test("all data clients use decoded credentials, an explicit port and URI TLS mode", t => {
  const backup = runStep(t, "Back up staging data", { connection: encodedConnection })
  assert.equal(backup.status, 0, backup.stderr)
  const restore = runStep(t, "Restore and verify staging data", {
    carryDirectory: backup.carryDirectory, connection: encodedConnection,
  })
  assert.equal(restore.status, 0, restore.stderr)
  assert.match(restore.stdout, /Verified staging data row counts for all 4 tables/)
  for (const result of [backup, restore]) {
    for (const secret of [encodedConnection.url, encodedConnection.env.PGPASSWORD, encodeURIComponent(encodedConnection.env.PGPASSWORD)]) {
      assert.ok(!(result.stdout + result.stderr + result.calls).includes(secret))
    }
  }
})

test("data restore refuses an incomplete backup", t => {
  const result = runStep(t, "Restore and verify staging data", { then: ["Apply migrations to the replacement database"] })
  assert.notEqual(result.status, 0)
  assert.match(result.stderr, /backup is incomplete/)
  assert.doesNotMatch(result.calls, /pg_restore|dotnet/)
})

for (const counts of [
  '["public", "Users", 3]\n["public", "Habits", 13]\n["public", "EmptyTable", 0]\n["public", "__EFMigrationsHistory", 7]\n',
  '["public", "Users", 4]\n["public", "Habits", 12]\n["public", "__EFMigrationsHistory", 7]\n',
  '["public", "Users", 4]\n["public", "Habits", 12]\n["public", "EmptyTable", 0]\n["public", "__EFMigrationsHistory", 7]\n["other", "Extra", 0]\n',
]) {
  test(`data carry rejects changed counts or tables: ${counts.trim()}`, t => {
    const backup = runStep(t, "Back up staging data")
    assert.equal(backup.status, 0, backup.stderr)
    const restore = runStep(t, "Restore and verify staging data", { carryDirectory: backup.carryDirectory, counts,
      then: ["Apply migrations to the replacement database"] })
    assert.notEqual(restore.status, 0, restore.stdout)
    assert.match(restore.stderr, /Staging data row counts do not match/)
    assert.match(restore.stderr, /Restore and verify staging data/)
    assert.doesNotMatch(restore.calls, /dotnet/)
  })
}

for (const failure of ["output", "snapshot", "dump", "source counts", "archive"]) {
  test(`data backup blocks replacement when ${failure} fails`, t => {
    const result = runStep(t, "Back up staging data", { failure, then: [replaceStep] })
    assert.notEqual(result.status, 0)
    assert.ok(!existsSync(join(result.carryDirectory, "ready")))
    assert.doesNotMatch(result.calls, /"apply"/)
    assert.match(result.stderr, /Back up staging data/)
    assert.ok(!(result.stdout + result.stderr).includes(defaultPassword))
  })
}

for (const counts of ["", '["public", "Users", "4"]\n', '["public", "Users", 4]\n["public", "Users", 4]\n']) {
  test(`data backup rejects incomplete count output: ${JSON.stringify(counts)}`, t => {
    const result = runStep(t, "Back up staging data", { counts })
    assert.notEqual(result.status, 0)
    assert.ok(!existsSync(join(result.carryDirectory, "ready")))
  })
}

for (const failure of ["restore", "destination counts"]) {
  test(`data carry stops before migrations when ${failure} fails`, t => {
    const backup = runStep(t, "Back up staging data")
    assert.equal(backup.status, 0, backup.stderr)
    const result = runStep(t, "Restore and verify staging data", { carryDirectory: backup.carryDirectory, failure,
      then: ["Apply migrations to the replacement database"] })
    assert.notEqual(result.status, 0)
    assert.doesNotMatch(result.calls, /dotnet/)
    assert.match(result.stderr, /Restore and verify staging data/)
    assert.ok(!(result.stdout + result.stderr).includes(defaultPassword))
  })
}

test("local staging data is deleted after success and after failure", t => {
  for (const failure of ["", "source counts"]) {
    const backup = runStep(t, "Back up staging data", { failure })
    const cleanup = runStep(t, "Delete local staging data", { carryDirectory: backup.carryDirectory })
    assert.equal(cleanup.status, 0, cleanup.stderr)
    assert.ok(!existsSync(backup.carryDirectory))
  }
})

test("replacement still rejects changes to the environment group link", t => {
  const result = runStep(t, replaceStep, { unsafe: true })
  assert.notEqual(result.status, 0)
  assert.doesNotMatch(result.calls, /"apply"/)
  assert.match(result.stderr, /render_env_group_link\.staging_database/)
})

for (const command of ["plan", "show", "apply", "output"]) {
  test(`replacement reports a failed Terraform ${command} command`, t => {
    const result = runStep(t, replaceStep, { failure: command })
    assert.equal(result.status, 42, result.stderr)
    assert.match(result.stderr, /Replace staging database and refresh its API connection/)
    assert.match(result.stderr, new RegExp(`terraform .*${command}`))
    assert.match(result.stderr, /42/)
    assert.equal(result.output, "")
  })
}

for (const name of ["Apply migrations to the replacement database", "Seed the owner account"]) {
  test(`${name} stops when a connection output cannot be read`, t => {
    const result = runStep(t, name, { failure: "output" })
    assert.equal(result.status, 42, result.stderr)
    assert.doesNotMatch(result.calls, /dotnet/)
    assert.match(result.stderr, new RegExp(name))
  })
}

for (const { name } of steps) {
  for (const script of ["false", "exit 7", 'value="$(false)"', "false | cat"]) {
    test(`${name} diagnoses ${script}`, t => {
      const result = runStep(t, name, { script })
      assert.notEqual(result.status, 0)
      assert.match(result.stderr, new RegExp(name))
      assert.ok(result.stderr.includes(script), result.stderr)
    })
  }
}

const suspendStep = "Suspend the staging API before replacing its database"
const resumeStep = "Resume the staging API before its deploy"
const liveStep = "Confirm the staging API is live after its deploy"
const settleStep = "Settle the staging API after a failed replacement"
const serviceUrl = "https://api.render.com/v1/services/srv-reseed-test"

function runJob(t, names, options = {}) {
  const env = Object.fromEntries(names.map((name, index) => [`STEP_${index}`, stepScript(name)]))
  env.SETTLE = stepScript(settleStep)
  const driver = `failed=0
for i in ${Array.from(names.keys()).join(" ")}; do
  var="STEP_$i"
  if ((failed == 0)) && ! bash -e -c "\${!var}"; then failed=1; fi
done
if ((failed == 1)) && grep -q '^requested=true$' "$GITHUB_OUTPUT" && ! grep -q '^resumed=true$' "$GITHUB_OUTPUT"; then
  bash -e -c "$SETTLE" || exit 70
fi
exit "$failed"`
  return runStep(t, names[0], { ...options, script: driver, env: { ...env, ...options.env } })
}

test("the API is suspended before the replacement and resumed after migrations and before the deploy", () => {
  const names = steps.map(step => step.name)
  const suspend = names.indexOf(suspendStep)
  const replace = names.indexOf(replaceStep)
  const migrate = names.indexOf("Apply migrations to the replacement database")
  const resume = names.indexOf(resumeStep)
  const deploy = names.indexOf("Deploy the staging API and wait for that deploy")
  const live = names.indexOf(liveStep)
  const settle = names.indexOf(settleStep)
  assert.ok(suspend >= 0 && suspend < replace, "Suspend before the apply step")
  assert.ok(resume > migrate && resume < deploy, "Resume after the migrations and before the deploy")
  assert.ok(live > deploy && settle > live)
  assert.ok(suspend > names.indexOf("Back up staging data"), "The old database serves until its backup is done")
  for (const name of [suspendStep, resumeStep, liveStep]) {
    assert.match(steps.find(step => step.name === name).body, /^        if: steps.age.outputs.replace == 'true'$/m)
  }
  assert.match(steps.find(step => step.name === settleStep).body,
    /^        if: \(failure\(\) \|\| cancelled\(\)\) && steps\.suspend\.outputs\.requested == 'true' && steps\.resume\.outputs\.resumed != 'true'$/m)
  assert.match(workflow, /^  group: api-release-staging$/m)
})

test("a replacement run suspends, applies, then resumes", t => {
  const result = runJob(t, [suspendStep, replaceStep, resumeStep, liveStep])
  assert.equal(result.status, 0, result.stderr)
  const calls = result.calls.split("\n").filter(Boolean)
  const suspend = calls.findIndex(line => line.endsWith(`${serviceUrl}/suspend`))
  const apply = calls.findIndex(line => line.includes('"apply"'))
  const resume = calls.findIndex(line => line.endsWith(`${serviceUrl}/resume`))
  assert.ok(suspend >= 0 && apply > suspend && resume > apply, result.calls)
  assert.equal(calls.filter(line => line.endsWith("/suspend") || line.endsWith("/resume")).length, 2)
  assert.equal(result.output, `requested=true\ndatabase_id=${databaseId}\nresumed=true\n`)
  assert.ok(!(result.stdout + result.stderr + result.summary).includes(renderKey))
})

for (const failure of ["suspend", "resume"]) {
  test(`${failure} answering a non-2xx status fails the step`, t => {
    const result = runStep(t, failure === "suspend" ? suspendStep : resumeStep, { failure })
    assert.notEqual(result.status, 0)
    assert.match(result.stderr, new RegExp(`Render ${failure} request for srv-reseed-test answered HTTP 409: service is busy`))
    assert.equal(result.output, "")
  })
}

test("a failed suspend stops the job before the apply and leaves the old database alone", t => {
  const result = runJob(t, [suspendStep, replaceStep], { failure: "suspend" })
  assert.notEqual(result.status, 0)
  assert.doesNotMatch(result.calls, /"apply"|"plan"/)
  assert.doesNotMatch(result.calls, /\/resume/)
  assert.ok(!existsSync(join(root, "apply-started")))
})

test("a suspend that never reports suspended fails and resumes before the apply", t => {
  const result = runJob(t, [suspendStep, replaceStep], { stuck: true })
  assert.notEqual(result.status, 0)
  assert.match(result.stderr, /reports not_suspended, not suspended/)
  assert.doesNotMatch(result.calls, /"apply"/)
  assert.match(result.calls, /\/resume/)
})

test("a resume that never reports live fails the step", t => {
  const result = runStep(t, resumeStep, { serviceState: "suspended", stuck: true })
  assert.notEqual(result.status, 0)
  assert.match(result.stderr, /reports suspended, not not_suspended/)
  assert.equal(result.output, "")
})

test("the live check fails while the service reports suspended", t => {
  assert.notEqual(runStep(t, liveStep, { serviceState: "suspended" }).status, 0)
  assert.equal(runStep(t, liveStep).status, 0)
})

for (const [label, options] of [
  ["the plan fails", { failure: "plan" }],
  ["the plan guard rejects the plan", { unsafe: true }],
]) {
  test(`a failure before the apply resumes the service: ${label}`, t => {
    const result = runJob(t, [suspendStep, replaceStep], options)
    assert.notEqual(result.status, 0)
    assert.doesNotMatch(result.calls, /"apply"/)
    assert.ok(result.calls.trimEnd().split("\n").some(line => line.endsWith(`${serviceUrl}/resume`)), result.calls)
    assert.match(result.summary, /resumed on the old database/)
  })
}

for (const [label, names, options] of [
  ["the apply fails", [suspendStep, replaceStep], { failure: "apply" }],
  ["the restore fails after the apply", [suspendStep, replaceStep, "Restore and verify staging data"], {}],
  ["the resume fails after the apply", [suspendStep, replaceStep, resumeStep], { failure: "resume" }],
]) {
  test(`a failure after the apply leaves the service suspended and names it: ${label}`, t => {
    const result = runJob(t, names, options)
    assert.notEqual(result.status, 0)
    assert.match(result.calls, /"apply"/)
    assert.equal(result.calls.split("\n").filter(line => line.endsWith("/resume")).length, names.includes(resumeStep) ? 1 : 0)
    assert.equal(result.summary.trimEnd().split("\n").length, 1)
    assert.ok(result.summary.includes("srv-reseed-test stays suspended"))
    assert.ok(result.summary.includes(`${serviceUrl}/resume`))
    assert.ok(!(result.stdout + result.stderr + result.summary).includes(renderKey))
  })
}

test("a failure after the resume does not suspend or settle the service again", t => {
  const result = runJob(t, [suspendStep, replaceStep, resumeStep, "Restore and verify staging data"])
  assert.notEqual(result.status, 0)
  assert.equal(result.summary, "")
  assert.equal(result.calls.split("\n").filter(line => line.endsWith("/resume")).length, 1)
})
