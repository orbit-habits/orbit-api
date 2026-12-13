import unittest

from mutation_diff import spans, stryker_command


class SpansTests(unittest.TestCase):
    def test_maps_each_added_line_range_to_its_utf16_span(self):
        text = "a\r\nbé\n𝄞c\nd\n"
        patch = "@@ -1,0 +2,2 @@\n+bé\n+𝄞c\n@@ -4 +4 @@\n-x\n+d\n"
        self.assertEqual(spans(text, patch), [(3, 10), (10, 12)])

    def test_skips_a_pure_deletion(self):
        self.assertEqual(spans("a\nb\n", "@@ -2,1 +1,0 @@\n-x\n"), [])

    def test_runs_from_the_src_project_with_each_referencing_test_project(self):
        cwd, command = stryker_command("Orbit.Domain", "abc123", ["**/Entities/SentReminder.cs{1..9}"])
        self.assertEqual(cwd, "src/Orbit.Domain")
        self.assertEqual(command, [
            "dotnet", "stryker", "--config-file", "../../tests/Orbit.Infrastructure.Tests/stryker-config.json",
            "--since:abc123", "--project", "Orbit.Domain.csproj",
            "--test-project", "../../tests/Orbit.Domain.Tests/Orbit.Domain.Tests.csproj",
            "--test-project", "../../tests/Orbit.Application.Tests/Orbit.Application.Tests.csproj",
            "--test-project", "../../tests/Orbit.Infrastructure.Tests/Orbit.Infrastructure.Tests.csproj",
            "--mutate", "**/Entities/SentReminder.cs{1..9}",
        ])


if __name__ == "__main__":
    unittest.main()
