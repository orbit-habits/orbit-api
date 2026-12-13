using System.Linq.Expressions;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// A differential test. The oracle is the text that the model reads: the habit index of the real
/// <see cref="SystemPromptBuilder"/> and the result of the real <see cref="QueryHabitsTool"/>. The n of each
/// <c>(n of N)</c> label there must be the place that <see cref="ChangeListCompiler"/> checks and selects by.
/// </summary>
public class IndexLabelPlacesTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static readonly DateTime Epoch = new(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);

    private static readonly Regex IndexLine = new(
        "^\\s*- \"(?<title>.*)\"(?: \\((?<n>\\d+) of (?<total>\\d+)\\))? \\| (?<id>[0-9a-f]{8}-[0-9a-f-]{27})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex QueryLine = new(
        "^- \"(?<title>.*)\"(?: \\((?<n>\\d+) of (?<total>\\d+)\\))? \\| ID: (?<id>[0-9a-f]{8}-[0-9a-f-]{27})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const int Active = 0;
    private const int CompletedToday = 1;
    private const int CompletedEarlier = 2;
    private const int NoParent = 0;
    private const int ParentA = 1;
    private const int ParentB = 2;
    private const int MissingParent = 3;

    public sealed record HabitSpec(string Title, int Parent, int Completion, int? Position, int CreatedTick, bool InPrompt = true);

    public sealed record AccountSpec(IReadOnlyList<HabitSpec> Habits);

    public static class AccountArbitrary
    {
        private static readonly string[] Titles = ["Water", "water", "Água", "Agua", "Run"];

        private static Gen<HabitSpec> HabitGen =>
            from title in Gen.Elements(Titles)
            from parent in Gen.Elements(NoParent, NoParent, ParentA, ParentA, ParentB, MissingParent)
            from completion in Gen.Elements(Active, Active, Active, CompletedToday, CompletedEarlier)
            from position in Gen.Elements<int?>(null, null, 0, 1, 2)
            from tick in Gen.Choose(0, 2)
            from inPrompt in Gen.Elements(true, true, true, true, false)
            select new HabitSpec(title, parent, completion, position, tick, inPrompt);

        public static Arbitrary<AccountSpec> Account() =>
            Gen.Choose(0, 12).SelectMany(count => Gen.ArrayOf(HabitGen, count))
                .Select(habits => new AccountSpec(habits)).ToArbitrary();
    }

    private sealed record Account(IReadOnlyList<Habit> All, IReadOnlyList<Habit> Prompt, bool Partial)
    {
        public IReadOnlySet<Guid> DoneToday => Prompt
            .Where(habit => habit.Logs.Any(log => log.Date == Today)).Select(habit => habit.Id).ToHashSet();
    }

    private static Habit Make(string title, Guid? parentId, int completion, int? position, int tick)
    {
        var day = completion == CompletedEarlier ? Today.AddDays(-1) : Today;
        var habit = completion == Active
            ? Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1,
                DueDate: Today, ParentHabitId: parentId, Position: position, CreatedAtUtc: Epoch.AddMinutes(tick))).Value
            : Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, title, null, null,
                DueDate: day, ParentHabitId: parentId, Position: position, CreatedAtUtc: Epoch.AddMinutes(tick))).Value;
        if (completion != Active)
            habit.Log(day);
        return habit;
    }

    private static Account Build(AccountSpec spec)
    {
        var parentA = Make("Parent A", null, Active, null, 0);
        var parentB = Make("Parent B", null, Active, null, 0);
        var missing = Guid.NewGuid();
        Guid? ParentOf(int parent) => parent switch { ParentA => parentA.Id, ParentB => parentB.Id, MissingParent => missing, _ => null };
        var habits = spec.Habits.Select(item => (Item: item, Habit: Make(item.Title, ParentOf(item.Parent), item.Completion, item.Position, item.CreatedTick))).ToArray();
        IReadOnlyList<Habit> all = [parentA, parentB, .. habits.Select(entry => entry.Habit)];
        IReadOnlyList<Habit> prompt = [parentA, parentB, .. habits.Where(entry => entry.Item.InPrompt).Select(entry => entry.Habit)];
        return new Account(all, prompt, habits.Any(entry => !entry.Item.InPrompt));
    }

    private static Account Build(params HabitSpec[] habits) => Build(new AccountSpec(habits));

    private static IReadOnlyDictionary<Guid, (int N, int Total)> Parse(string text, Regex line, string? from = null)
    {
        var lines = text.Split('\n');
        if (from is not null)
            lines = [.. lines.SkipWhile(item => !item.StartsWith(from, StringComparison.Ordinal)).Skip(1)];
        return lines.Select(item => line.Match(item)).Where(match => match.Success && match.Groups["n"].Success)
            .ToDictionary(match => Guid.Parse(match.Groups["id"].Value),
                match => (int.Parse(match.Groups["n"].Value), int.Parse(match.Groups["total"].Value)));
    }

    private static IReadOnlySet<Guid> Printed(string text, Regex line, string? from = null)
    {
        var lines = text.Split('\n');
        if (from is not null)
            lines = [.. lines.SkipWhile(item => !item.StartsWith(from, StringComparison.Ordinal)).Skip(1)];
        return lines.Select(item => line.Match(item)).Where(match => match.Success)
            .Select(match => Guid.Parse(match.Groups["id"].Value)).ToHashSet();
    }

    private static string RenderIndex(Account account) => new SystemPromptBuilder().BuildAccountContext(
        new PromptBuildRequest(account.Prompt, UserToday: Today, IsHabitIndexPartial: account.Partial));

    private static async Task<string> RenderQuery(Account account)
    {
        var habitRepo = Substitute.For<IGenericRepository<Habit>>();
        var userRepo = Substitute.For<IGenericRepository<User>>();
        var dates = Substitute.For<IUserDateService>();
        var user = User.Create("Reader", "index-label@example.test").Value;
        user.SetTimeZone("UTC");
        userRepo.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(user);
        dates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        var habits = account.All;
        habitRepo.ProjectAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<ChatHabitCandidate>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<IQueryable<Habit>, IQueryable<ChatHabitCandidate>>>(1)(
                habits.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).AsQueryable()).ToArray());
        habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<IQueryable<Habit>, IQueryable<Habit>>>(1)(
                habits.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).AsQueryable()).ToArray());
        habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToList().AsReadOnly());
        var tool = new QueryHabitsTool(habitRepo, userRepo, dates, Substitute.For<IHabitScheduleLogReader>());
        var result = await tool.ExecuteAsync(JsonDocument.Parse("{\"limit\":200}").RootElement, UserId, default);
        result.Success.Should().BeTrue(result.Error);
        return result.EntityName!;
    }

    private delegate IReadOnlyDictionary<Guid, int> ServerRule(Account account);

    private static IReadOnlyDictionary<Guid, int> ServerPlaces(Account account) => ChangeListCompiler.IndexPlaces(account.Prompt);

    private static IReadOnlyList<ProposedChange> Select(Account account, IReadOnlyList<ProposedChange> changes) =>
        ChangeListCompiler.WithPlacedRecords(changes, account.Prompt);

    private static ProposedChange DeclaredPlace(Guid record, int place) => new("change", "bulk_update_habits",
        JsonDocument.Parse($"{{\"filter\":{{\"habit_ids\":[\"{record}\"]}}}}").RootElement.Clone(), Places: [place]);

    private static string Describe(Account account, Guid id) =>
        $"habit \"{account.All.First(habit => habit.Id == id).Title}\" ({id})";

    /// <summary>Every place where the server rule and the text of the model disagree, each named by habit.</summary>
    private static async Task<IReadOnlyList<string>> Mismatches(Account account, ServerRule server, bool checkSelection = true)
    {
        var index = RenderIndex(account);
        var labels = Parse(index, IndexLine, "### Active Habit Index:");
        var places = server(account);
        var found = new List<string>();
        foreach (var habit in account.Prompt)
        {
            var label = labels.TryGetValue(habit.Id, out var shown) ? shown.N : (int?)null;
            var place = places.TryGetValue(habit.Id, out var computed) ? computed : (int?)null;
            if (label != place)
                found.Add($"{Describe(account, habit.Id)}: the index label is {(label is null ? "none" : $"n={label}")}, the server place is {(place is null ? "none" : place.ToString())}");
        }
        if (checkSelection)
            found.AddRange(SelectionMismatches(account, labels));
        if (!account.Partial)
            found.AddRange(await QueryMismatches(account, labels));
        return found;
    }

    private static IEnumerable<string> SelectionMismatches(Account account, IReadOnlyDictionary<Guid, (int N, int Total)> labels)
    {
        foreach (var habit in account.Prompt)
        {
            var declared = DeclaredPlace(habit.Id, labels.TryGetValue(habit.Id, out var label) ? label.N : 1);
            var selected = Select(account, [declared])[0];
            if (label.N == 0)
            {
                if (!ReferenceEquals(selected, declared))
                    yield return $"{Describe(account, habit.Id)}: the index prints no label, and the server selected records at place 1";
                continue;
            }
            var ids = selected.Arguments.GetProperty("filter").GetProperty("habit_ids").EnumerateArray().Select(item => item.GetString()).ToArray();
            if (!ids.SequenceEqual([habit.Id.ToString()]))
                yield return $"{Describe(account, habit.Id)}: the index label is n={label.N}, and the server selected {string.Join(", ", ids)} at that place";
        }
    }

    private static async Task<IEnumerable<string>> QueryMismatches(Account account, IReadOnlyDictionary<Guid, (int N, int Total)> labels)
    {
        var read = Parse(await RenderQuery(account), QueryLine);
        return labels.Where(entry => !read.TryGetValue(entry.Key, out var shown) || shown.N != entry.Value.N)
            .Select(entry => $"{Describe(account, entry.Key)}: the index label is n={entry.Value.N}, the query_habits label is {(read.TryGetValue(entry.Key, out var other) ? $"n={other.N}" : "none")}");
    }

    private static async Task AssertAgrees(Account account)
    {
        var mismatches = await Mismatches(account, ServerPlaces);
        mismatches.Should().BeEmpty(string.Join(Environment.NewLine, mismatches));
    }

    [Property(Arbitrary = new[] { typeof(AccountArbitrary) }, MaxTest = 200, Replay = "(60002760,60002761)")]
    public async Task GeneratedAccounts_PrintTheSamePlaceThatTheServerChecks(AccountSpec spec) => await AssertAgrees(Build(spec));

    [Fact]
    public async Task CaseVariant_PrintsNoLabelAndHasNoPlace()
    {
        var account = Build(new("Water", ParentA, Active, null, 0), new("water", ParentA, Active, null, 1));
        await AssertAgrees(account);
        Parse(RenderIndex(account), IndexLine, "### Active Habit Index:").Should().BeEmpty();
    }

    [Fact]
    public async Task AccentVariant_PrintsNoLabelAndHasNoPlace()
    {
        var account = Build(new("Water", ParentA, Active, null, 0), new("Água", ParentA, Active, null, 1), new("Agua", ParentA, Active, null, 2));
        await AssertAgrees(account);
        Parse(RenderIndex(account), IndexLine, "### Active Habit Index:").Should().BeEmpty();
    }

    [Fact]
    public async Task SameTitleUnderTwoParents_PrintsNoLabelAndHasNoPlace()
    {
        var account = Build(new("Water", ParentA, Active, null, 0), new("Water", ParentB, Active, null, 1));
        await AssertAgrees(account);
        Parse(RenderIndex(account), IndexLine, "### Active Habit Index:").Should().BeEmpty();
    }

    [Fact]
    public async Task CompletedSiblingThatTheIndexHides_DoesNotMoveTheOthers()
    {
        var account = Build(new("Water", ParentA, CompletedEarlier, 0, 0), new("Water", ParentA, Active, 1, 1), new("Water", ParentA, Active, 2, 2));
        await AssertAgrees(account);
        var labels = Parse(RenderIndex(account), IndexLine, "### Active Habit Index:");
        labels.Values.Should().OnlyContain(label => label.Total == 2).And.HaveCount(2);
    }

    [Fact]
    public async Task ChildWhoseParentIsNotInTheSet_AgreesWithTheIndex()
    {
        var account = Build(new("Water", MissingParent, Active, null, 0), new("Water", MissingParent, Active, null, 1), new("Run", NoParent, Active, null, 2));
        await AssertAgrees(account);
    }

    [Fact]
    public async Task PartialIndex_AgreesForEachHabitShown()
    {
        var account = Build(new("Water", ParentA, Active, 0, 0), new("Water", ParentA, Active, 1, 1), new("Water", ParentA, Active, 2, 2, InPrompt: false));
        account.Partial.Should().BeTrue();
        var mismatches = await Mismatches(account, ServerPlaces);
        mismatches.Should().BeEmpty(string.Join(Environment.NewLine, mismatches));
        Parse(RenderIndex(account), IndexLine, "### Active Habit Index:").Values.Should().OnlyContain(label => label.Total == 2).And.HaveCount(2);
    }

    [Fact]
    public async Task PreFixRule_FailsTheCheckAndNamesTheHabit()
    {
        IReadOnlyDictionary<Guid, int> PreFix(Account account) => HabitAppListOrder.Order(account.Prompt.Where(habit => !habit.IsCompleted))
            .GroupBy(habit => HabitNameMatcher.TitleKey(habit.Title))
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select((habit, index) => (habit.Id, Place: index + 1)))
            .ToDictionary(entry => entry.Id, entry => entry.Place);
        var account = Build(new("Water", ParentA, Active, null, 0), new("water", ParentA, Active, null, 1));

        var mismatches = await Mismatches(account, PreFix, checkSelection: false);

        mismatches.Should().HaveCount(2);
        mismatches.Should().OnlyContain(message => message.Contains("the index label is none") && message.Contains("the server place is"));
        mismatches.Should().Contain(message => message.Contains(account.All.First(habit => habit.Title == "water").Id.ToString()) && message.Contains("\"water\""));
    }
}
