#!/usr/bin/env node
// WHY: Stryker.NET keeps a mutant only when a --mutate span holds its whole node, so each span grows to its statement
// and the gate reads the JSON report by line: https://stryker-mutator.io/docs/stryker-net/configuration/
import { execFileSync, spawnSync } from "node:child_process"
import { existsSync, readFileSync, readdirSync, rmSync } from "node:fs"
import { basename, dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"

const TOOLS_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "..")
const GENERATED = [".Designer.cs", ".g.cs", ".generated.cs"]
const FAILING = new Set(["Survived", "NoCoverage"])
const COMMENT_OR_LITERAL = /\/\/[^\n]*|\/\*[\s\S]*?\*\/|\$*("{3,})[\s\S]*?\1|(?:\$@|@\$?)"(?:[^"]|"")*"|\$?"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])+'/g
const git = (cwd, ...args) => execFileSync("git", args, { cwd, encoding: "utf8", maxBuffer: 64 * 1024 * 1024 })

/** Returns each added line range of a zero-context diff as [first, last], 1-based. */
export function addedLines(patch) {
  return [...patch.matchAll(/^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@/gm)]
    .filter(([, , count = "1"]) => count !== "0").map(([, start, count = "1"]) => [Number(start), Number(start) + Number(count) - 1])
}

/** Maps each added line range that holds code or a literal to a UTF-16 span that grows to the nearest ; { or } outside a nested ( or [. */
export function textSpans(text, ranges) {
  const code = text.replace(COMMENT_OR_LITERAL, (match) => (match[0] === "/" ? " " : "x").repeat(match.length))
  const depth = new Int32Array(code.length), offsets = [0]
  for (let i = 0, open = 0; i < code.length; i++) {
    if (")]".includes(code[i])) open--
    depth[i] = open
    if ("([".includes(code[i])) open++
    if (text[i] === "\n" || i === code.length - 1) offsets.push(i + 1)
  }
  const boundary = (i, low) => ";{}".includes(code[i]) && depth[i] <= low
  return ranges.flatMap(([firstLine, lastLine]) => {
    const start = offsets[firstLine - 1], held = code.slice(start, offsets[lastLine])
    if (!held.trim()) return []
    let first = start + held.length - held.trimStart().length, last = start + held.trimEnd().length - 1
    const floor = depth.subarray(first, last + 1).reduce((a, b) => Math.min(a, b))
    for (let low = floor; first > 0 && !boundary(first, low); ) low = Math.min(low, depth[--first])
    for (let low = floor; last < code.length - 1 && !boundary(last, low); ) low = Math.min(low, depth[++last])
    return [[first, last + 1]]
  })
}

/** Lists the changed .cs files of each src/ project, with their added lines and their --mutate spans. */
export function plan(base, pathspecs = [], cwd = process.cwd()) {
  if (!/^[A-Za-z0-9][A-Za-z0-9/._~^-]*$/.test(base ?? "")) throw new Error(`Invalid base ref: ${base}`)
  for (const spec of pathspecs) if (!/^src(?:\/[A-Za-z0-9._-]+)*\/?$/.test(spec)) throw new Error(`Invalid src path: ${spec}`)
  const range = `${base}...HEAD`, runs = {}
  for (const path of git(cwd, "diff", "--name-only", "--no-renames", "--diff-filter=AM", range, "--", ...(pathspecs.length ? pathspecs : ["src"])).split("\n")) {
    const match = /^src\/([^/]+)\/(.+\.cs)$/.exec(path)
    if (!match || match[1].startsWith("Orbit.Analyzers") || path.includes("/Migrations/") || GENERATED.some((suffix) => path.endsWith(suffix))) continue
    const lines = addedLines(git(cwd, "diff", "--unified=0", "--no-renames", range, "--", path))
    const spans = textSpans(readFileSync(join(cwd, path), "utf8").replace(/^\uFEFF/, ""), lines)
    if (spans.length) (runs[match[1]] ??= []).push({ path, file: match[2], lines, spans })
  }
  return runs
}

/** Filters the tests to the classes whose file names a type of the changed files, or a type of a src/ file that names one. */
export function testFilter(files, cwd) {
  const sources = new Map(git(cwd, "ls-files", "src", "tests").split("\n").filter((path) => path.endsWith(".cs") && !path.includes("/Migrations/"))
    .map((path) => [path, readFileSync(join(cwd, path), "utf8").replace(COMMENT_OR_LITERAL, " ")]))
  const types = (path) => [...sources.get(path).matchAll(/\b(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?)\s+([A-Z]\w*)/g)].map(([, name]) => name)
  const naming = (folder, names) => [...sources.keys()].filter((path) => path.startsWith(folder) && sources.get(path).match(/\b[A-Z]\w*/g)?.some((word) => names.has(word)))
  const changed = new Set(files.flatMap(({ path }) => [basename(path, ".cs"), ...types(path)]))
  const reached = new Set([...changed, ...naming("src/", changed).flatMap(types)])
  const classes = [...new Set(naming("tests/", reached).flatMap(types))].filter((name) => name.endsWith("Tests")).sort()
  if (!classes.length) throw new Error(`No test names a type of ${files.map(({ path }) => path).join(", ")}`)
  return `(${classes.map((name) => `FullyQualifiedName~.${name}.`).join("|")})&FullyQualifiedName!~.TokenizerMemoryProbeTests.`
}

/** Builds the Stryker.NET command that runs from src/<project> against every test project that references it. Orbit.Memory.Tests holds load checks only. */
function strykerCommand(project, since, files, output, cwd) {
  const tests = readdirSync(join(cwd, "tests")).sort().map((name) => [`tests/${name}/${name}.csproj`, name])
    .filter(([path, name]) => name !== "Orbit.Memory.Tests" && existsSync(join(cwd, path)) && readFileSync(join(cwd, path), "utf8").includes(`${project}.csproj"`))
  if (!tests.length) throw new Error(`No test project references src/${project}`)
  return ["dotnet", "stryker", "--config-file", join(TOOLS_ROOT, "tests/Orbit.Infrastructure.Tests/stryker-config.json"), `--since:${since}`, "--project", `${project}.csproj`,
    ...tests.flatMap(([path]) => ["--test-project", `../../${path}`]), "--reporter", "ClearText", "--reporter", "Json", "--output", output,
    "--test-case-filter", testFilter(files, cwd),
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
    const output = join(cwd, "StrykerOutput", project), command = strykerCommand(project, since, files, output, cwd)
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
