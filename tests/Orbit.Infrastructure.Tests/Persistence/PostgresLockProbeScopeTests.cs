using System.Text.RegularExpressions;
using FluentAssertions;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>
/// The Postgres tests run at the same time on one server, and each test database is a copy of one template, so a table has the same object id in every copy.
/// The lock and activity views list every database of the server, so a probe that does not scope its query to its own database or connection
/// sees the lock wait of a parallel test and stops waiting too early. That turned the persistence part of main red (orbit-habits/orbit-tickets#3108).
/// </summary>
public class PostgresLockProbeScopeTests
{
    private static readonly Regex Probe = new(@"pg_locks|pg_stat_activity", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex StatementEnd = new(@"""""""|"";|"",", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly Regex Scope = new(@"current_database\(\)|\bpid\s*=|application_name", RegexOptions.None, TimeSpan.FromSeconds(1));

    [Fact]
    public void EachLockProbeOfATest_ReadsOnlyItsOwnDatabaseOrConnection()
    {
        var probes = Probes().ToList();

        probes.Should().NotBeEmpty("the Postgres tests wait on locks of their own database");
        probes.Where(probe => !Scope.IsMatch(probe.Statement)).Select(probe => $"{probe.File}: {probe.Statement}")
            .Should().BeEmpty("a probe of pg_locks or pg_stat_activity must filter by current_database(), a pid or the application name of its run");
    }

    private static IEnumerable<(string File, string Statement)> Probes()
    {
        var tests = Path.Combine(Root(), "tests");
        var skipped = new[] { "bin", "obj" };
        foreach (var path in Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(tests, path);
            if (relative.Split(Path.DirectorySeparatorChar).Any(part => skipped.Contains(part))) continue;
            if (Path.GetFileName(path) == $"{nameof(PostgresLockProbeScopeTests)}.cs") continue;
            var source = File.ReadAllText(path);
            foreach (Match match in Probe.Matches(source))
            {
                var lineStart = source.LastIndexOf('\n', match.Index) + 1;
                if (source[lineStart..match.Index].TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
                var end = StatementEnd.Match(source, match.Index);
                var statement = source[match.Index..(end.Success ? end.Index : source.Length)];
                yield return (relative, statement);
            }
        }
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orbit.slnx")))
            directory = directory.Parent;
        return directory!.FullName;
    }
}
