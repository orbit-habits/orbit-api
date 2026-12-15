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

/// <summary>A differential test. The oracle is the text that the model reads: the habit index of the real <see cref="SystemPromptBuilder"/>
/// and the result of the real <see cref="QueryHabitsTool"/>. Each n of an <c>(n of N)</c> label there is the place that <see cref="ChangeListCompiler"/> checks.</summary>
public class IndexLabelPlacesTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static readonly DateTime Epoch = new(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly Regex Label = new("^\\s*- \"(?<title>.*)\"(?: \\((?<n>\\d+) of \\d+\\))? \\| (?:ID: )?(?<id>[0-9a-f-]{36})", RegexOptions.CultureInvariant);
    private const int Active = 0, CompletedToday = 1, CompletedEarlier = 2;
    private const int NoParent = 0, ParentA = 1, ParentB = 2, MissingParent = 3;

    public sealed record HabitSpec(string Title, int Parent, int Completion, int? Position, int Tick, bool InPrompt = true);
    public static class AccountArbitrary
    {
        private static Gen<HabitSpec> HabitGen =>
            from title in Gen.Elements("Water", "water", "Água", "Agua", "Run")
            from parent in Gen.Elements(NoParent, NoParent, ParentA, ParentA, ParentB, MissingParent)
            from completion in Gen.Elements(Active, Active, Active, CompletedToday, CompletedEarlier)
            from position in Gen.Elements<int?>(null, null, 0, 1, 2)
            from tick in Gen.Choose(0, 2)
            from inPrompt in Gen.Elements(true, true, true, true, false)
            select new HabitSpec(title, parent, completion, position, tick, inPrompt);

        public static Arbitrary<HabitSpec[]> Account() => Gen.Choose(0, 12).SelectMany(count => Gen.ArrayOf(HabitGen, count)).ToArbitrary();
    }

    private sealed record Account(IReadOnlyList<Habit> All, IReadOnlyList<Habit> Prompt, bool Partial, IReadOnlySet<Guid> DoneToday);

    private static Habit Make(string title, Guid? parentId, int completion, int? position, int tick)
    {
        var day = completion == CompletedEarlier ? Today.AddDays(-1) : Today;
        var habit = Habit.Create(completion == Active
            ? new HabitCreateParams(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, DueDate: Today,
                ParentHabitId: parentId, Position: position, CreatedAtUtc: Epoch.AddMinutes(tick))
            : new HabitCreateParams(HabitSchedule.OneTime, UserId, title, null, null, DueDate: day,
                ParentHabitId: parentId, Position: position, CreatedAtUtc: Epoch.AddMinutes(tick))).Value;
        if (completion != Active)
            habit.Log(day);
        return habit;
    }

    private static Account Build(params HabitSpec[] specs)
    {
        var parents = new[] { Make("Parent A", null, Active, null, 0), Make("Parent B", null, Active, null, 0) };
        var habits = specs.Select(spec => (spec.InPrompt, Habit: Make(spec.Title,
            spec.Parent switch { ParentA => parents[0].Id, ParentB => parents[1].Id, MissingParent => Guid.Empty, _ => null },
            spec.Completion, spec.Position, spec.Tick))).ToArray();
        List<Habit> all = [.. parents, .. habits.Select(entry => entry.Habit)];
        return new Account(all, [.. parents, .. habits.Where(entry => entry.InPrompt).Select(entry => entry.Habit)],
            habits.Any(entry => !entry.InPrompt), HabitTodaySnapshot.FromLoadedHabits(all, Today).DoneTodayIds);
    }

    /// <summary>Each habit that the text prints after the heading, with the n of its <c>(n of N)</c> label or null.</summary>
    private static Dictionary<Guid, int?> Labels(string text, string? heading = null) => text.Split('\n')
        .SkipWhile(line => heading is not null && !line.StartsWith(heading, StringComparison.Ordinal))
        .Select(line => Label.Match(line)).Where(match => match.Success)
        .ToDictionary(match => Guid.Parse(match.Groups["id"].Value), match => match.Groups["n"].Success ? int.Parse(match.Groups["n"].Value) : (int?)null);

    private static Dictionary<Guid, int?> IndexLabels(Account account) => Labels(new SystemPromptBuilder().BuildAccountContext(
        new PromptBuildRequest(account.Prompt, UserToday: Today, IsHabitIndexPartial: account.Partial,
            DoneTodayHabitIds: account.DoneToday)), "### Active Habit Index:");

    private static async Task<Dictionary<Guid, int?>> QueryLabels(Account account)
    {
        var habitRepo = Substitute.For<IGenericRepository<Habit>>();
        var userRepo = Substitute.For<IGenericRepository<User>>();
        var dates = Substitute.For<IUserDateService>();
        userRepo.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(User.Create("Reader", "index-label@example.test").Value);
        dates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        IQueryable<Habit> Where(Expression<Func<Habit, bool>> filter) => account.All.Where(filter.Compile()).AsQueryable();
        habitRepo.ProjectAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<Func<IQueryable<Habit>, IQueryable<ChatHabitCandidate>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<IQueryable<Habit>, IQueryable<ChatHabitCandidate>>>(1)(Where(call.ArgAt<Expression<Func<Habit, bool>>>(0))).ToArray());
        habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<IQueryable<Habit>, IQueryable<Habit>>>(1)(Where(call.ArgAt<Expression<Func<Habit, bool>>>(0))).ToArray());
        habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Where(call.ArgAt<Expression<Func<Habit, bool>>>(0)).ToList().AsReadOnly());
        var tool = new QueryHabitsTool(habitRepo, userRepo, dates, Substitute.For<IHabitScheduleLogReader>());
        var result = await tool.ExecuteAsync(JsonDocument.Parse("{\"limit\":200}").RootElement, UserId, default);
        result.Success.Should().BeTrue(result.Error);
        return Labels(result.EntityName!);
    }

    private static IReadOnlyList<Habit[]> Groups(Account account) => SiblingTitleDisambiguator.IndexGroups(account.Prompt, habit => account.DoneToday.Contains(habit.Id));

    private static string Name(Account account, Guid id) => $"habit \"{account.All.First(habit => habit.Id == id).Title}\" ({id})";

    private static string Show(int? n) => n is null ? "none" : $"n={n}";

    /// <summary>Every habit whose place in the server rule differs from the label that the model reads, each named.</summary>
    private static async Task<List<string>> Mismatches(Account account, Func<Account, IReadOnlyDictionary<Guid, int>> server, bool selection = true)
    {
        var labels = IndexLabels(account);
        var places = server(account);
        var found = new List<string>();
        foreach (var habit in account.Prompt)
        {
            int? label = labels.GetValueOrDefault(habit.Id), place = places.TryGetValue(habit.Id, out var p) ? p : null;
            if (label != place)
                found.Add($"{Name(account, habit.Id)}: the index label is {Show(label)}, the server place is {Show(place)}");
            if (!selection)
                continue;
            var declared = new ProposedChange("change", "bulk_update_habits",
                JsonDocument.Parse($"{{\"filter\":{{\"habit_ids\":[\"{habit.Id}\"]}}}}").RootElement.Clone(), Places: [label ?? 1]);
            var selected = ChangeListCompiler.WithPlacedRecords([declared], Groups(account))[0];
            var ids = selected.Arguments.GetProperty("filter").GetProperty("habit_ids").EnumerateArray().Select(id => id.GetString()).ToArray();
            if (label is null ? !ReferenceEquals(selected, declared) : !ids.SequenceEqual([habit.Id.ToString()]))
                found.Add($"{Name(account, habit.Id)}: the index label is {Show(label)}, the server selected {string.Join(", ", ids)} at place {label ?? 1}");
        }
        if (!account.Partial)
        {
            var read = await QueryLabels(account);
            found.AddRange(read.Where(entry => labels.TryGetValue(entry.Key, out var label) && label != entry.Value)
                .Select(entry => $"{Name(account, entry.Key)}: the index label is {Show(labels[entry.Key])}, the query_habits label is {Show(entry.Value)}"));
        }
        return found;
    }

    private static async Task AssertAgrees(Account account)
    {
        var mismatches = await Mismatches(account, account => ChangeListCompiler.IndexPlaces(Groups(account)));
        mismatches.Should().BeEmpty(string.Join(Environment.NewLine, mismatches));
    }

    [Property(Arbitrary = [typeof(AccountArbitrary)], MaxTest = 200)]
    public async Task GeneratedAccounts_PrintTheSamePlaceThatTheServerChecks(HabitSpec[] habits) => await AssertAgrees(Build(habits));

    [Theory]
    [InlineData("Water", "water", true)]
    [InlineData("Água", "Agua", true)]
    [InlineData("Water", "Water", false)]
    public async Task CaseAccentAndParentVariants_PrintNoLabelAndHaveNoPlace(string first, string second, bool oneParent)
    {
        var account = Build(new(first, ParentA, Active, null, 0), new(second, oneParent ? ParentA : ParentB, Active, null, 1));
        await AssertAgrees(account);
        IndexLabels(account).Values.Should().OnlyContain(n => n == null);
    }

    [Theory]
    [InlineData(ParentA, true)]
    [InlineData(ParentA, false)]
    [InlineData(MissingParent, true)]
    public async Task CompletedSiblingOrphansAndPartialIndex_AgreeWithTheIndex(int parent, bool inPrompt)
    {
        var account = Build(new("Water", parent, CompletedEarlier, 0, 0), new("Water", parent, Active, 1, 1),
            new("Water", parent, Active, 2, 2), new("Water", parent, Active, 3, 3, inPrompt));
        account.Partial.Should().Be(!inPrompt);
        await AssertAgrees(account);
    }

    [Fact]
    public async Task PreFixRule_FailsTheCheckAndNamesTheHabit()
    {
        static IReadOnlyDictionary<Guid, int> PreFix(Account account) => HabitAppListOrder.Order(AccountHabits.Of([.. account.Prompt.Where(habit => !habit.IsCompleted)]))
            .GroupBy(habit => HabitNameMatcher.TitleKey(habit.Title)).Where(group => group.Count() > 1)
            .SelectMany(group => group.Select((habit, index) => (habit.Id, Place: index + 1))).ToDictionary(entry => entry.Id, entry => entry.Place);
        var account = Build(new("Water", ParentA, Active, null, 0), new("water", ParentA, Active, null, 1));
        var water = account.All.First(habit => habit.Title == "water").Id;

        var mismatches = await Mismatches(account, PreFix, selection: false);

        mismatches.Should().HaveCount(2).And.Contain($"habit \"water\" ({water}): the index label is none, the server place is n=2");
    }
}
