#!/usr/bin/env node
// WHY: Run Stryker.NET only on the changed src/ lines: https://stryker-mutator.io/docs/stryker-net/configuration/
import { execFileSync, spawnSync } from "node:child_process"
import { readFileSync } from "node:fs"
import { join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
const TEST_PROJECTS = {
  "Orbit.Domain": ["tests/Orbit.Domain.Tests", "tests/Orbit.Application.Tests", "tests/Orbit.Infrastructure.Tests"],
  "Orbit.Application": ["tests/Orbit.Application.Tests", "tests/Orbit.Infrastructure.Tests"],
  "Orbit.Infrastructure": ["tests/Orbit.Application.Tests", "tests/Orbit.Infrastructure.Tests"],
  "Orbit.Api": ["tests/Orbit.Infrastructure.Tests"], "Orbit.Analyzers": ["tests/Orbit.Analyzers.Tests"],
  "Orbit.Analyzers.CodeFixes": ["tests/Orbit.Analyzers.Tests"],
}
const GENERATED = [".Designer.cs", ".g.cs", ".generated.cs"]
const git = (cwd, ...args) => execFileSync("git", args, { cwd, encoding: "utf8", maxBuffer: 64 * 1024 * 1024 })
export function spans(text, patch) {
  const lines = text.replace(/^\uFEFF/, "").match(/[^\r\n]*(?:\r\n|\r|\n)|[^\r\n]+/g) ?? [], offsets = [0], result = []
  for (const line of lines) offsets.push(offsets.at(-1) + line.length)
  for (const [, s, c] of patch.matchAll(/^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@/gm))
    if (Number(c ?? 1) > 0) result.push([offsets[Math.min(Number(s) - 1, lines.length)], offsets[Math.min(Number(s) - 1 + Number(c ?? 1), lines.length)]])
  return result
}
export function plan(base, pathspecs = [], cwd = process.cwd()) {
  if (!base || !/^[A-Za-z0-9][A-Za-z0-9/._~^-]*$/.test(base)) throw new Error(`Invalid base ref: ${base}`)
  for (const spec of pathspecs) if (!/^src(?:\/[A-Za-z0-9._-]+)*\/?$/.test(spec)) throw new Error(`Invalid src path: ${spec}`)
  const changed = git(cwd, "diff", "--name-only", "--no-renames", "--diff-filter=AM", `${base}...HEAD`, "--", ...(pathspecs.length ? pathspecs : ["src"]))
  const runs = {}
  for (const path of changed.split("\n").filter(Boolean)) {
    const match = /^src\/([^/]+)\/(.+\.cs)$/.exec(path)
    if (!match || !Object.hasOwn(TEST_PROJECTS, match[1]) || GENERATED.some(s => path.endsWith(s)) || path.includes("/Migrations/")) continue
    const found = spans(readFileSync(join(cwd, path), "utf8"), git(cwd, "diff", "--unified=0", "--no-renames", `${base}...HEAD`, "--", path))
    if (found.length) (runs[match[1]] ??= []).push(`**/${match[2]}${found.map(([a, b]) => `{${a}..${b}}`).join("")}`)
  }
  return runs
}
export function strykerCommand(project, since, globs) {
  const dirs = TEST_PROJECTS[project], cfg = dirs.includes("tests/Orbit.Infrastructure.Tests") ? "tests/Orbit.Infrastructure.Tests" : dirs[0]
  return { cwd: `src/${project}`, command: ["dotnet", "stryker", "--config-file", `../../${cfg}/stryker-config.json`, `--since:${since}`, "--project", `${project}.csproj`,
    ...dirs.flatMap(d => ["--test-project", `../../${d}/${d.slice(d.lastIndexOf("/") + 1)}.csproj`]), ...globs.flatMap(g => ["--mutate", g])] }
}
export function main(argv, cwd = process.cwd(), run = (cmd, dir) => spawnSync(cmd[0], cmd.slice(1), { cwd: join(cwd, dir), stdio: "inherit" }).status) {
  const dry = argv.includes("--plan"), [base, ...rest] = argv.filter(a => a !== "--plan" && a !== "")
  const runs = plan(base, rest, cwd), since = git(cwd, "merge-base", "--end-of-options", base, "HEAD").trim()
  let failed = false
  for (const [project, globs] of Object.entries(runs)) {
    const { cwd: dir, command } = strykerCommand(project, since, globs)
    console.log(`[${dir}] ${command.join(" ")}`)
    if (!dry && run(command, dir) !== 0) { console.log(`::error::A mutant survived in the changed code of ${project}.csproj. The Stryker report above names the line.`); failed = true }
  }
  return failed ? 1 : 0
}
if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) process.exit(main(process.argv.slice(2)))
