#!/usr/bin/env python3
"""Run Stryker.NET only on the src/ lines that changed since a base commit.

A mutant that survives in a changed line is a branch that no test guards, so the run fails.
Stryker.NET mutate spans are character indices: https://stryker-mutator.io/docs/stryker-net/configuration/
Stryker.NET resolves since only as a branch, a tag or a full SHA, so the base goes in as its SHA.
Usage:

    mutation_diff.py <base> [--plan] [pathspec...]
"""
import re
import subprocess
import sys

TEST_PROJECTS = {
    "Orbit.Domain": "tests/Orbit.Domain.Tests",
    "Orbit.Application": "tests/Orbit.Application.Tests",
    "Orbit.Infrastructure": "tests/Orbit.Infrastructure.Tests",
    "Orbit.Api": "tests/Orbit.Infrastructure.Tests",
    "Orbit.Analyzers": "tests/Orbit.Analyzers.Tests",
    "Orbit.Analyzers.CodeFixes": "tests/Orbit.Analyzers.Tests",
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


def plan(base: str, pathspecs: list[str]) -> dict[tuple[str, str], list[str]]:
    changed = git("diff", "--name-only", "--no-renames", "--diff-filter=AM", f"{base}...HEAD", "--", *(pathspecs or ["src"]))
    runs: dict[tuple[str, str], list[str]] = {}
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
            key = (TEST_PROJECTS[parts[1]], f"{parts[1]}.csproj")
            runs.setdefault(key, []).append(f"**/{parts[2]}" + "".join(f"{{{a}..{b}}}" for a, b in found))
    return runs


def main(argv: list[str]) -> int:
    base, dry = argv[0], "--plan" in argv
    runs = plan(base, [a for a in argv[1:] if a != "--plan"])
    since = git("rev-parse", "--verify", f"{base}^{{commit}}").strip()
    failed = False
    for (test_dir, project), globs in runs.items():
        command = ["dotnet", "stryker", f"--since:{since}", "--project", project]
        command += [arg for glob in globs for arg in ("--mutate", glob)]
        print(f"[{test_dir}] {' '.join(command)}", flush=True)
        if not dry and subprocess.call(command, cwd=test_dir) != 0:
            print(f"::error::A mutant survived in the changed code of {project}. The Stryker report above names the line.")
            failed = True
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
