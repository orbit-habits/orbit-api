#!/usr/bin/env python3
"""Run Stryker.NET only on the src/ lines that changed since a base commit (https://stryker-mutator.io/docs/stryker-net/configuration/)."""
import re
import subprocess
import sys

TEST_PROJECTS = {
    "Orbit.Domain": ("tests/Orbit.Domain.Tests", "tests/Orbit.Application.Tests", "tests/Orbit.Infrastructure.Tests"),
    "Orbit.Application": ("tests/Orbit.Application.Tests", "tests/Orbit.Infrastructure.Tests"),
    "Orbit.Infrastructure": ("tests/Orbit.Application.Tests", "tests/Orbit.Infrastructure.Tests"),
    "Orbit.Api": ("tests/Orbit.Infrastructure.Tests",),
    "Orbit.Analyzers": ("tests/Orbit.Analyzers.Tests",),
    "Orbit.Analyzers.CodeFixes": ("tests/Orbit.Analyzers.Tests",),
}
GENERATED = (".Designer.cs", ".g.cs", ".generated.cs")
HUNK = re.compile(r"^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@", re.M)


def git(*args: str) -> str:
    return subprocess.check_output(["git", *args], text=True, encoding="utf-8")


def utf16_length(text: str) -> int:
    return len(text.encode("utf-16-le")) // 2


def spans(text: str, patch: str) -> list[tuple[int, int]]:
    """Map each added line range of a zero-context patch to a UTF-16 span of the new text."""
    lines = text.splitlines(keepends=True)
    offsets = [0]
    for line in lines:
        offsets.append(offsets[-1] + utf16_length(line))
    result = []
    for match in HUNK.finditer(patch):
        start, count = int(match.group(1)), int(match.group(2) or 1)
        if count > 0:
            result.append((offsets[start - 1], offsets[min(start - 1 + count, len(lines))]))
    return result


def plan(base: str, pathspecs: list[str]) -> dict[str, list[str]]:
    changed = git("diff", "--name-only", "--no-renames", "--diff-filter=AM", f"{base}...HEAD", "--", *(pathspecs or ["src"]))
    runs: dict[str, list[str]] = {}
    for path in changed.splitlines():
        parts = path.split("/", 2)
        if len(parts) < 3 or parts[0] != "src" or parts[1] not in TEST_PROJECTS:
            continue
        if not path.endswith(".cs") or path.endswith(GENERATED) or "/Migrations/" in path:
            continue
        patch = git("diff", "--unified=0", "--no-renames", f"{base}...HEAD", "--", path)
        with open(path, encoding="utf-8-sig", newline="") as source:
            found = spans(source.read(), patch)
        if found:
            runs.setdefault(parts[1], []).append(f"**/{parts[2]}" + "".join(f"{{{a}..{b}}}" for a, b in found))
    return runs


def stryker_command(project: str, since: str, globs: list[str]) -> tuple[str, list[str]]:
    test_dirs = TEST_PROJECTS[project]
    config_dir = "tests/Orbit.Infrastructure.Tests" if "tests/Orbit.Infrastructure.Tests" in test_dirs else test_dirs[0]
    command = ["dotnet", "stryker", "--config-file", f"../../{config_dir}/stryker-config.json", f"--since:{since}", "--project", f"{project}.csproj"]
    command += [arg for d in test_dirs for arg in ("--test-project", f"../../{d}/{d.rsplit('/', 1)[1]}.csproj")]
    command += [arg for glob in globs for arg in ("--mutate", glob)]
    return f"src/{project}", command


def main(argv: list[str]) -> int:
    base, dry = argv[0], "--plan" in argv
    runs = plan(base, [a for a in argv[1:] if a != "--plan"])
    since = git("rev-parse", "--verify", f"{base}^{{commit}}").strip()
    failed = False
    for project, globs in runs.items():
        cwd, command = stryker_command(project, since, globs)
        print(f"[{cwd}] {' '.join(command)}", flush=True)
        if not dry and subprocess.call(command, cwd=cwd) != 0:
            print(f"::error::A mutant survived in the changed code of {project}.csproj. The Stryker report above names the line.")
            failed = True
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
