import assert from "node:assert/strict"
import { execFileSync } from "node:child_process"
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join } from "node:path"
import { test } from "node:test"
import { main, spans, strykerCommand } from "../mutation-diff.mjs"
test("spans maps each added line range to its UTF-16 span and skips pure deletions", () => {
  assert.deepEqual(spans("\uFEFFa\r\nbé\n𝄞c\nd\n", "@@ -1,0 +2,2 @@\n+bé\n+𝄞c\n@@ -4 +4 @@\n-x\n+d\n"), [[3, 10], [10, 12]])
  assert.deepEqual(spans("a\nb\n", "@@ -2,1 +1,0 @@\n-x\n"), [])
})
test("strykerCommand runs from the src project with every referencing test project", () => {
  assert.deepEqual(strykerCommand("Orbit.Domain", "abc123", ["**/Entities/SentReminder.cs{1..9}"]), { cwd: "src/Orbit.Domain",
    command: ["dotnet", "stryker", "--config-file", "../../tests/Orbit.Infrastructure.Tests/stryker-config.json", "--since:abc123", "--project", "Orbit.Domain.csproj",
      "--test-project", "../../tests/Orbit.Domain.Tests/Orbit.Domain.Tests.csproj", "--test-project", "../../tests/Orbit.Application.Tests/Orbit.Application.Tests.csproj",
      "--test-project", "../../tests/Orbit.Infrastructure.Tests/Orbit.Infrastructure.Tests.csproj", "--mutate", "**/Entities/SentReminder.cs{1..9}"] })
})
test("main resolves the full merge-base SHA, filters by mutation_paths, and fails on a survivor", t => {
  const root = mkdtempSync(join(tmpdir(), "orbit-mutation-diff-")), calls = []
  t.after(() => rmSync(root, { recursive: true, force: true }))
  const git = (...args) => execFileSync("git", args, { cwd: root, encoding: "utf8" }).trim()
  const write = (p, s) => { mkdirSync(dirname(join(root, p)), { recursive: true }); writeFileSync(join(root, p), s) }
  git("init", "-q", "-b", "main"); git("config", "user.name", "t"); git("config", "user.email", "t@e.org")
  write("src/Orbit.Infrastructure/Services/A.cs", "line1\n"); write("src/Orbit.Domain/Entities/B.cs", "b1\n")
  git("add", "."); git("commit", "-q", "-m", "base"); const base = git("rev-parse", "HEAD")
  write("src/Orbit.Infrastructure/Services/A.cs", "line1\nadded\n"); write("src/Orbit.Domain/Entities/B.cs", "b1\nb2\n")
  write("src/Orbit.Infrastructure/Migrations/2026_M.cs", "m\n"); write("src/Orbit.Infrastructure/Generated.g.cs", "g\n")
  git("add", "."); git("commit", "-q", "-m", "head")
  assert.equal(main(["HEAD~1", "src/Orbit.Infrastructure/Services/A.cs"], root, (cmd, dir) => (calls.push([dir, cmd]), 1)), 1)
  assert.equal(calls.length, 1)
  assert.ok(calls[0][0] === "src/Orbit.Infrastructure" && calls[0][1].includes(`--since:${base}`) && calls[0][1].includes("**/Services/A.cs{6..12}"))
})
