#!/usr/bin/env node
// WHY: Stryker.NET keeps a mutant only when a --mutate span holds its whole node, so each span grows to its statement
// and the gate reads the JSON report by line: https://stryker-mutator.io/docs/stryker-net/configuration/
import { execFileSync, spawnSync } from "node:child_process"
import { existsSync, readFileSync, readdirSync, rmSync } from "node:fs"
import { basename, dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"

const TOOLS_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "..")
const INFRA_TESTS = "tests/Orbit.Infrastructure.Tests"
const TEST_PROJECTS = {
  "Orbit.Domain": ["tests/Orbit.Domain.Tests", "tests/Orbit.Application.Tests", "tests/Orbit.Infrastructure.Tests"],
  "Orbit.Application": ["tests/Orbit.Application.Tests", "tests/Orbit.Infrastructure.Tests"],
  "Orbit.Infrastructure": ["tests/Orbit.Application.Tests", "tests/Orbit.Infrastructure.Tests"],
  "Orbit.Api": ["tests/Orbit.Infrastructure.Tests"],
  "Orbit.Analyzers": ["tests/Orbit.Analyzers.Tests"],
  "Orbit.Analyzers.CodeFixes": ["tests/Orbit.Analyzers.Tests"],
}
const GENERATED = [".Designer.cs", ".g.cs", ".generated.cs"]
const FAILING = new Set(["Survived", "NoCoverage"])
const git = (cwd, ...args) => execFileSync("git", args, { cwd, encoding: "utf8", maxBuffer: 64 * 1024 * 1024 })

/** Returns each added line range of a zero-context diff as [first, last], 1-based. */
export function addedLines(patch) {
  return [...patch.matchAll(/^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@/gm)]
    .filter(([, , count = "1"]) => count !== "0").map(([, start, count = "1"]) => [Number(start), Number(start) + Number(count) - 1])
}

function triviaEnd(text, i) {
  const after = (token, from, extra) => (text.indexOf(token, from) < 0 ? text.length : text.indexOf(token, from) + extra)
  if (text.startsWith("//", i)) return after("\n", i, 0)
  if (text.startsWith("/*", i)) return after("*/", i + 2, 2)
  const literal = /^([$@]*)("{3,}|"|')/.exec(text.slice(i, i + 16))
  if (!literal) return i
  const [opening, prefix, quote] = literal, verbatim = prefix.includes("@")
  if (quote.length > 1) return after(quote, i + opening.length, quote.length)
  for (let j = i + opening.length; j < text.length; j++) {
    if (!verbatim && text[j] === "\\") j++
    else if (verbatim && text[j] === quote && text[j + 1] === quote) j++
    else if (text[j] === quote) return j + 1
    else if (!verbatim && text[j] === "\n") return j
  }
  return text.length
}

/** Maps each added line range that holds code or a literal to a UTF-16 span that grows to the nearest ; { or } outside a nested ( or [. */
export function textSpans(text, ranges) {
  const code = new Uint8Array(text.length), depth = new Int32Array(text.length)
  for (let i = 0, open = 0; i < text.length; i++) {
    const end = triviaEnd(text, i)
    if (end > i) {
      depth.fill(open, i, end)
      code.fill(text[i] === "/" ? 0 : 2, i, end)
      i = end - 1
      continue
    }
    if (text[i] === ")" || text[i] === "]") open--
    code[i] = /\s/.test(text[i]) ? 0 : 1
    depth[i] = open
    if (text[i] === "(" || text[i] === "[") open++
  }
  const boundary = (i, low) => code[i] === 1 && ";{}".includes(text[i]) && depth[i] <= low
  const offsets = [0]
  for (const line of text.match(/[^\r\n]*(?:\r\n|\r|\n)|[^\r\n]+/g) ?? []) offsets.push(offsets.at(-1) + line.length)
  const spans = []
  for (const [firstLine, lastLine] of ranges) {
    let first = offsets[Math.min(firstLine - 1, offsets.length - 1)], last = offsets[Math.min(lastLine, offsets.length - 1)] - 1
    if (!code.subarray(first, last + 1).some(Boolean)) continue
    while (code[first] === 0) first++
    while (code[last] === 0) last--
    const floor = Math.min(...depth.subarray(first, last + 1))
    for (let low = floor; first > 0 && !boundary(first, low); ) low = Math.min(low, depth[--first])
    for (let low = floor; last < text.length - 1 && !boundary(last, low); ) low = Math.min(low, depth[++last])
    spans.push([first, last + 1])
  }
  return spans
}

/** Lists the changed .cs files of each src/ project, with their added lines and their --mutate spans. */
export function plan(base, pathspecs = [], cwd = process.cwd()) {
  if (!/^[A-Za-z0-9][A-Za-z0-9/._~^-]*$/.test(base ?? "")) throw new Error(`Invalid base ref: ${base}`)
  for (const spec of pathspecs) if (!/^src(?:\/[A-Za-z0-9._-]+)*\/?$/.test(spec)) throw new Error(`Invalid src path: ${spec}`)
  const range = `${base}...HEAD`, runs = {}
  for (const path of git(cwd, "diff", "--name-only", "--no-renames", "--diff-filter=AM", range, "--", ...(pathspecs.length ? pathspecs : ["src"])).split("\n")) {
    const match = /^src\/([^/]+)\/(.+\.cs)$/.exec(path)
    if (!match || !Object.hasOwn(TEST_PROJECTS, match[1]) || path.includes("/Migrations/") || GENERATED.some((suffix) => path.endsWith(suffix))) continue
    const lines = addedLines(git(cwd, "diff", "--unified=0", "--no-renames", range, "--", path))
    const spans = textSpans(readFileSync(join(cwd, path), "utf8").replace(/^\uFEFF/, ""), lines)
    if (spans.length) (runs[match[1]] ??= []).push({ path, file: match[2], lines, spans })
  }
  return runs
}

/** Builds the Stryker.NET command that runs from src/<project> against every test project that references it. */
export function strykerCommand(project, since, files, output) {
  const tests = TEST_PROJECTS[project], config = join(TOOLS_ROOT, tests.includes(INFRA_TESTS) ? INFRA_TESTS : tests[0], "stryker-config.json")
  return ["dotnet", "stryker", "--config-file", config, `--since:${since}`, "--project", `${project}.csproj`,
    ...tests.flatMap((test) => ["--test-project", `../../${test}/${basename(test)}.csproj`]), "--reporter", "ClearText", "--reporter", "Json", "--output", output,
    ...files.flatMap(({ file, spans }) => ["--mutate", `**/${file}${spans.map(([a, b]) => `{${a}..${b}}`).join("")}`])]
}

/** Returns each survived or uncovered mutant of the report whose lines touch an added line. */
export function survivors(report, files) {
  return Object.entries(report.files ?? {}).flatMap(([key, entry]) => {
    const name = key.replaceAll("\\", "/"), file = files.find(({ file }) => name === file || name.endsWith(`/${file}`))
    return (file ? entry.mutants ?? [] : [])
      .filter(({ status, location: { start, end } }) => FAILING.has(status) && file.lines.some(([a, b]) => start.line <= b && end.line >= a))
      .map(({ status, mutatorName, replacement, location }) => ({ path: file.path, line: location.start.line, status, mutatorName, replacement }))
  })
}

const escape = (value) => String(value).replaceAll("%", "%25").replaceAll("\r", "%0D").replaceAll("\n", "%0A")
const runStryker = (command, dir) => spawnSync(command[0], command.slice(1), { cwd: dir, stdio: "inherit" }).status

export function main(argv, cwd = process.cwd(), run = runStryker) {
  const dry = argv.includes("--plan"), [base, ...paths] = argv.filter((arg) => arg !== "--plan" && arg !== "")
  const runs = plan(base, paths, cwd), since = git(cwd, "merge-base", "--end-of-options", base, "HEAD").trim()
  if (!Object.keys(runs).length) console.log("No changed src/ line to mutate.")
  let failed = false
  for (const [project, files] of Object.entries(runs)) {
    const output = join(cwd, "StrykerOutput", project), command = strykerCommand(project, since, files, output)
    console.log(`[src/${project}] ${command.join(" ")}`)
    if (dry) continue
    rmSync(output, { recursive: true, force: true })
    const status = run(command, join(cwd, "src", project))
    const report = existsSync(output) && readdirSync(output, { recursive: true }).find((path) => basename(path) === "mutation-report.json")
    if (status !== 0 || !report) {
      console.log(`::error::Stryker.NET exited ${status} on ${project}.csproj${report ? "" : " and wrote no mutation-report.json"}.`)
      failed = true
      continue
    }
    for (const { path, line, status, mutatorName, replacement } of survivors(JSON.parse(readFileSync(join(output, report), "utf8")), files)) {
      console.log(`::error file=${path},line=${line}::${status} mutant (${escape(mutatorName)}): no test fails when this changed code becomes ${escape(replacement)}`)
      failed = true
    }
  }
  return failed ? 1 : 0
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) process.exit(main(process.argv.slice(2)))
