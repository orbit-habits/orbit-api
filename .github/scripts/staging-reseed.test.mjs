import assert from "node:assert/strict"
import { existsSync, mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join, resolve } from "node:path"
import { spawnSync } from "node:child_process"
import { test } from "node:test"
import { buildJobOptions, writeMocks } from "../../infra/fixtures/staging-reseed/mocks.mjs"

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
  const { planPath, callsPath, outputPath, summaryPath, serviceStatePath } = writeMocks(directory, plans, options)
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
    MOCK_SERVICE_STATE: serviceStatePath,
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

const [suspendStep, resumeStep, deployStep, liveStep, settleStep] = [
  "Suspend the staging API before replacing its database", "Resume the staging API before its deploy",
  "Deploy the staging API and wait for that deploy", "Confirm the staging API is live after its deploy", "Settle the staging API after a failed replacement",
]
const serviceUrl = "https://api.render.com/v1/services/srv-reseed-test"
const runJob = (t, names, options) => runStep(t, names[0], buildJobOptions(steps, stepScript, ageStep, settleStep, names, options))

test("the API is suspended before replacement and resumed after migrations and before deploy", () => {
  const idx = name => steps.findIndex(step => step.name === name)
  assert.ok(idx(suspendStep) > idx("Back up staging data") && idx(suspendStep) < idx(replaceStep))
  assert.ok(idx(resumeStep) > idx("Apply migrations to the replacement database") && idx(resumeStep) < idx(deployStep) && idx(liveStep) > idx(deployStep) && idx(settleStep) > idx(liveStep))
  for (const name of [suspendStep, resumeStep, liveStep]) assert.match(steps[idx(name)].body, /^        if: steps\.age\.outputs\.replace == 'true'$/m)
  assert.match(steps[idx(settleStep)].body, /^        if: \(failure\(\) \|\| cancelled\(\)\) && steps\.suspend\.outputs\.requested == 'true' && steps\.resume\.outputs\.resumed != 'true'$/m)
  assert.match(workflow, /^  group: api-release-staging$/m)
})
test("a replacement run suspends, applies, restores, migrates, resumes, deploys and checks live", t => {
  const result = runJob(t, [suspendStep, replaceStep, "Restore and verify staging data", "Apply migrations to the replacement database", resumeStep, deployStep, liveStep], { carryDirectory: runStep(t, "Back up staging data").carryDirectory })
  assert.equal(result.status, 0, result.stderr)
  const calls = result.calls.split("\n").filter(Boolean)
  const indices = [`${serviceUrl}/suspend`, '"apply"', '"--single-transaction"', "dotnet", `${serviceUrl}/resume`, `${serviceUrl}/deploys`, serviceUrl]
    .map((token, i) => i === 6 ? calls.findLastIndex(line => line.endsWith(token)) : calls.findIndex(line => line === token || line.endsWith(token) || line.includes(token)))
  assert.ok(indices.every((pos, i) => pos >= 0 && (i === 0 || pos > indices[i - 1])) && calls.filter(line => line.endsWith("/suspend") || line.endsWith("/resume")).length === 2, result.calls)
  assert.ok(result.output === `requested=true\ndatabase_id=${databaseId}\nresumed=true\n` && !(result.stdout + result.stderr + result.summary).includes(renderKey))
})
test("a young database run makes no suspend or resume call", t => {
  const result = runJob(t, [ageStep, suspendStep, replaceStep, resumeStep, deployStep, liveStep], { postgres: { id: databaseId, createdAt: new Date().toISOString(), expiresAt: "2099-01-01T00:00:00Z" } })
  assert.ok(result.status === 0 && !/\/suspend|\/resume|"apply"|\/deploys/.test(result.calls), result.stderr)
})
for (const failure of ["suspend", "resume"]) test(`${failure} answering a non-2xx status fails the step`, t => {
  const result = runStep(t, failure === "suspend" ? suspendStep : resumeStep, { failure })
  assert.ok(result.status !== 0 && result.output === "" && new RegExp(`Render ${failure} request for srv-reseed-test answered HTTP 409: service is busy`).test(result.stderr))
})
test("failed or stuck suspend and resume states enforce safe stop and live checks", t => {
  const refused = runJob(t, [suspendStep, replaceStep], { failure: "suspend" })
  const stuckSuspend = runJob(t, [suspendStep, replaceStep], { stuck: true })
  const stuckResume = runStep(t, resumeStep, { serviceState: "suspended", stuck: true })
  assert.ok(refused.status !== 0 && !/"apply"|"plan"|\/resume/.test(refused.calls))
  assert.ok(stuckSuspend.status !== 0 && /reports not_suspended, not suspended/.test(stuckSuspend.stderr) && !/"apply"/.test(stuckSuspend.calls) && /\/resume/.test(stuckSuspend.calls))
  assert.ok(stuckResume.status !== 0 && /reports suspended, not not_suspended/.test(stuckResume.stderr) && stuckResume.output === "")
  assert.ok(runStep(t, liveStep, { serviceState: "suspended" }).status !== 0 && runStep(t, liveStep).status === 0)
})
for (const [label, options] of [["the plan fails", { failure: "plan" }], ["the plan guard rejects the plan", { unsafe: true }]]) test(`a failure before the apply resumes the service: ${label}`, t => {
  const result = runJob(t, [suspendStep, replaceStep], options)
  assert.ok(result.status !== 0 && !/"apply"/.test(result.calls) && result.calls.includes(`${serviceUrl}/resume`) && /resumed on the old database/.test(result.summary))
})
for (const [label, names, options] of [
  ["the apply fails", [suspendStep, replaceStep], { failure: "apply" }], ["the restore fails after the apply", [suspendStep, replaceStep, "Restore and verify staging data"], {}],
]) test(`a failure after the apply resumes the service and warns about the database: ${label}`, t => {
  const result = runJob(t, names, options)
  assert.ok(result.status !== 0 && /"apply"/.test(result.calls) && result.calls.split("\n").filter(l => l.endsWith("/resume")).length === 1)
  assert.ok(result.summary.trimEnd().split("\n").length === 1 && result.summary.includes("srv-reseed-test resumed after the database replacement started") && /missing or unmigrated/.test(result.summary) && !(result.stdout + result.stderr + result.summary).includes(renderKey))
  assert.ok(result.calls.split("\n").filter(Boolean).findLastIndex(l => l === serviceUrl || l.endsWith(` ${serviceUrl}`)) > result.calls.split("\n").filter(Boolean).findIndex(l => l.endsWith("/resume")))
})
test("a failed resume step after the apply is retried by the settle step", t => {
  const result = runJob(t, [suspendStep, replaceStep, resumeStep], { failure: "resume" })
  assert.ok(result.status !== 0 && result.calls.split("\n").filter(l => l.endsWith("/resume")).length === 2 && /Render resume request for srv-reseed-test answered HTTP 409/.test(result.stderr) && result.summary === "")
})
test("a transient GET error during the state wait is retried", t => {
  const result = runStep(t, resumeStep, { serviceState: "suspended", getFailures: 2 })
  assert.ok(result.status === 0 && result.output === "resumed=true\n", result.stderr)
  assert.ok(runStep(t, resumeStep, { serviceState: "suspended", getFailures: 3 }).status !== 0)
})
test("the suspend step refuses a service that is not the staging API", t => {
  const result = runJob(t, [suspendStep, replaceStep], { env: { MOCK_SERVICE_NAME: "orbit-api" } })
  assert.ok(result.status !== 0 && result.output === "" && /is named orbit-api, not orbit-api-staging/.test(result.stderr) && !/\/suspend|\/resume|"plan"|"apply"/.test(result.calls))
  const unreadable = runStep(t, suspendStep, { getFailures: 3 })
  assert.ok(unreadable.status !== 0 && unreadable.output === "" && !/\/suspend/.test(unreadable.calls))
})
test("the service name of the script is the staging service name of infra", () => {
  assert.match(readFileSync(join(root, "infra/staging.tf"), "utf8"), /resource "render_web_service" "staging_api" \{[^}]*?name\s+=\s+"orbit-api-staging"/s)
})
test("a failure after the resume does not suspend or settle the service again", t => {
  const result = runJob(t, [suspendStep, replaceStep, resumeStep, "Restore and verify staging data"])
  assert.ok(result.status !== 0 && result.summary === "" && result.calls.split("\n").filter(line => line.endsWith("/resume")).length === 1)
})
