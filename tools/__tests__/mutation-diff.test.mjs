import assert from "node:assert/strict"
import { execFileSync } from "node:child_process"
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join, resolve } from "node:path"
import { test } from "node:test"
import { addedLines, main, plan, survivors, testFilter, textSpans } from "../mutation-diff.mjs"

const CHAIN = [
  "class A", "{", "    List<T> F(List<T> named)", "    {",
  "        var gained = named.Select(t => { return t; }).OrderByDescending(t => t.Done)",
  "            .ThenBy(t => t.Title, \"a;b}\").FirstOrDefault(); // c;}",
  "        return gained;", "    }", "}", "",
].join("\n")
const spanText = (text, ranges) => textSpans(text, ranges).map(([a, b]) => text.slice(a, b))

test("addedLines reads each added range and skips a pure deletion", () => {
  assert.deepEqual(addedLines("@@ -1,0 +2,2 @@\n+a\n+b\n@@ -4 +5 @@\n-x\n+d\n@@ -9,1 +8,0 @@\n-y\n"), [[2, 3], [5, 5]])
})

test("a changed continuation line grows to the whole statement, past a lambda body, a string and a comment", () => {
  assert.deepEqual(spanText(CHAIN, [[6, 6]]), [
    "{\n        var gained = named.Select(t => { return t; }).OrderByDescending(t => t.Done)\n            .ThenBy(t => t.Title, \"a;b}\").FirstOrDefault();",
  ])
})

test("a whole changed statement grows no further than the boundaries around it", () => {
  assert.deepEqual(spanText(CHAIN, [[7, 7]]), ["; // c;}\n        return gained;"])
  assert.deepEqual(spanText(CHAIN, [[8, 8]]), ["}"])
  assert.deepEqual(spanText("var s = @\"x\"\"\n;\";\n", [[2, 2]]), ["var s = @\"x\"\"\n;\";"])
})

test("a blank or comment-only range gives no span", () => {
  assert.deepEqual(textSpans("int a;\n\n// note;\nint b;\n", [[2, 3]]), [])
})

test("survivors keeps each survived or uncovered mutant that touches an added line of its own file", () => {
  const files = [{ path: "src/Orbit.Infrastructure/Services/A.cs", file: "Services/A.cs", lines: [[6, 6]] }]
  const mutant = (status, start, end) => ({ status, mutatorName: "Linq", replacement: "OrderBy", location: { start: { line: start }, end: { line: end } } })
  const report = { files: {
    "/w/src/Orbit.Infrastructure/Services/A.cs": { mutants: [mutant("Survived", 5, 6), mutant("NoCoverage", 6, 6), mutant("Killed", 6, 6), mutant("Survived", 5, 5), mutant("Timeout", 6, 6)] },
    "/w/src/Orbit.Infrastructure/Services/B.cs": { mutants: [mutant("Survived", 6, 6)] },
  } }
  assert.deepEqual(survivors(report, files).map(({ status, line }) => `${status}:${line}`), ["Survived:5", "NoCoverage:6"])
})

function repository(t) {
  const root = mkdtempSync(join(tmpdir(), "orbit-mutation-diff-"))
  t.after(() => rmSync(root, { recursive: true, force: true }))
  const git = (...args) => execFileSync("git", args, { cwd: root, encoding: "utf8" }).trim()
  const write = (files) => Object.entries(files).forEach(([path, text]) => {
    mkdirSync(dirname(join(root, path)), { recursive: true })
    writeFileSync(join(root, path), text)
  })
  git("init", "-q", "-b", "main")
  git("config", "user.name", "t")
  git("config", "user.email", "t@example.org")
  write({ "src/Orbit.Infrastructure/Services/A.cs": "int a;\n", "src/Orbit.Domain/Entities/B.cs": "int b;\n", "tests/CLAUDE.md": "# tests\n",
    "src/Orbit.Api/Caller.cs": "class Caller { A a; }\n", "src/Orbit.Api/Shapes.cs": "record struct Pair;\n",
    "src/Orbit.Api/notes.md": "class Noted { A a; }\n", "src/Orbit.Infrastructure/Migrations/Old.cs": "class Old { A a; }\n",
    "tests/Shared/CallerTests.cs": "class CallerTests { Caller c; }\n", "tests/Shared/PairTests.cs": "class PairTests { Pair p; }\n",
    "tests/Shared/Builder.cs": "class Builder { A a; }\n", "tests/Shared/ZTests.cs": "partial class ATests { A a; }\n",
    "tests/Shared/ZTests.More.cs": "partial class ATests { A more; }\n",
    "tests/Shared/OtherTests.cs": "class OtherTests { Builder b; Noted n; Old o; string s = \"A\"; } // A\n",
    ...Object.fromEntries(["Application", "Infrastructure", "Memory"].map((name) => [`tests/Orbit.${name}.Tests/Orbit.${name}.Tests.csproj`, '<ProjectReference Include="..\\..\\src\\Orbit.Infrastructure\\Orbit.Infrastructure.csproj" />'])) })
  git("add", ".")
  git("commit", "-q", "-m", "base")
  const base = git("rev-parse", "HEAD")
  write({ "src/Orbit.Infrastructure/Services/A.cs": "int a;\nint c;\n", "src/Orbit.Domain/Entities/B.cs": "\uFEFFint b;\nint d;\n",
    "src/Orbit.Infrastructure/Migrations/2026_M.cs": "int m;\n", "src/Orbit.Infrastructure/Persistence/Model.g.cs": "int g;\n",
    "src/Orbit.Infrastructure/Persistence/Model.Designer.cs": "int h;\n", "src/Orbit.Analyzers.CodeFixes/C.cs": "int u;\n",
    "src/Orbit.Infrastructure/Persistence/Model.generated.cs": "int k;\n" })
  git("add", ".")
  git("commit", "-q", "-m", "head")
  return { root, base }
}

test("plan skips migrations, generated files and the analyzers, keeps the path filter and refuses a bad input", (t) => {
  const { root } = repository(t)
  assert.deepEqual(plan("HEAD~1", [], root), {
    "Orbit.Domain": [{ path: "src/Orbit.Domain/Entities/B.cs", file: "Entities/B.cs", lines: [[1, 2]], spans: [[0, 13]] }],
    "Orbit.Infrastructure": [{ path: "src/Orbit.Infrastructure/Services/A.cs", file: "Services/A.cs", lines: [[2, 2]], spans: [[5, 13]] }],
  })
  assert.deepEqual(Object.keys(plan("HEAD~1", ["src/Orbit.Domain"], root)), ["Orbit.Domain"])
  assert.throws(() => plan("--output=x", [], root), /Invalid base ref/)
  assert.throws(() => plan(undefined, [], root), /Invalid base ref/)
  assert.throws(() => plan("HEAD~1", ["tests/Orbit.Domain.Tests"], root), /Invalid src path/)
})

test("testFilter reads the types that a changed file declares, and an empty selection throws", (t) => {
  const { root } = repository(t)
  assert.equal(testFilter([{ path: "src/Orbit.Api/Shapes.cs" }], root), "(FullyQualifiedName~.PairTests.)&FullyQualifiedName!~.TokenizerMemoryProbeTests.")
  assert.throws(() => testFilter([{ path: "src/Orbit.Domain/Entities/B.cs" }], root), /No test names a type of src\/Orbit.Domain\/Entities\/B.cs/)
})

test("main fails on a survivor of an added line, a Stryker error or a missing report, and passes on a survivor elsewhere", (t) => {
  const { root, base } = repository(t)
  const args = ["HEAD~1", "src/Orbit.Infrastructure/Services/A.cs"], logs = []
  const reportOf = (line) => ({ files: { "Services/A.cs": { mutants: [{ status: "Survived", mutatorName: "Equality", replacement: "!=\n%", location: { start: { line }, end: { line } } }] } } })
  const stryker = (status, report) => (command, dir) => {
    const output = command[command.indexOf("--output") + 1]
    assert.equal(dir, join(root, "src", "Orbit.Infrastructure"))
    assert.deepEqual(command, ["dotnet", "stryker", "--config-file", resolve(import.meta.dirname, "../../tests/Orbit.Infrastructure.Tests/stryker-config.json"),
      `--since:${base}`, "--project", "Orbit.Infrastructure.csproj", "--test-project", "../../tests/Orbit.Application.Tests/Orbit.Application.Tests.csproj",
      "--test-project", "../../tests/Orbit.Infrastructure.Tests/Orbit.Infrastructure.Tests.csproj", "--reporter", "ClearText", "--reporter", "Json",
      "--output", output, "--test-case-filter", "(FullyQualifiedName~.ATests.|FullyQualifiedName~.CallerTests.)&FullyQualifiedName!~.TokenizerMemoryProbeTests.",
      "--mutate", "**/Services/A.cs{5..13}"])
    if (report) mkdirSync(join(output, "reports"), { recursive: true })
    if (report) writeFileSync(join(output, "reports", "mutation-report.json"), JSON.stringify(report))
    return status
  }
  t.mock.method(console, "log", (line) => logs.push(line))
  assert.equal(main(args, root, stryker(0, reportOf(2))), 1)
  assert.ok(logs.includes("::error file=src/Orbit.Infrastructure/Services/A.cs,line=2::Survived mutant (Equality): no test fails when this changed code becomes !=%0A%25"))
  assert.equal(main(args, root, stryker(0, reportOf(1))), 0)
  assert.equal(main(args, root, stryker(1, reportOf(1))), 1)
  assert.equal(main(args, root, stryker(0, undefined)), 1)
  assert.equal(main(["--plan", ...args], root, () => assert.fail("--plan must not run Stryker")), 0)
  assert.throws(() => main(["HEAD~1", "src/Orbit.Domain"], root, () => assert.fail("no test project, no run")), /No test project references src\/Orbit.Domain/)
  assert.equal(main(["HEAD", "src/Orbit.Domain"], root, () => assert.fail("no change, no run")), 0)
})
