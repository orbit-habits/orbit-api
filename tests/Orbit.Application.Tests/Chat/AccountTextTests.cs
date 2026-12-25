using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Chat.Loop;

namespace Orbit.Application.Tests.Chat;

public class AccountTextTests
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly Guid _person = Guid.NewGuid(), _conversation = Guid.NewGuid();
    private readonly string[] _items = [.. Enumerable.Range(1, 40).Select(number => $"[{number:D8}] Item {number} | every day | planned today, not done")];

    private static IReadOnlyList<AccountSection> Account(params string[] items) => [new("# The account", ["Person: Ana."]), new("## Items", items)];

    private AccountWords Say(int order, string[] items, PreparedChange[]? prepared = null, string now = "Now.", int[]? earlier = null) =>
        AccountText.Write(_person, new(_conversation, order, (earlier ?? [.. Enumerable.Range(1, order - 1)]).ToHashSet()), Account(items), prepared ?? [], [now], _cache);

    private string[] Done(int number) => [.. _items.Select(item => item.StartsWith($"[{number:D8}]", StringComparison.Ordinal) ? $"[{number:D8}] Item {number} | every day | done today" : item)];

    [Fact]
    public void AnAccountThatDidNotChange_KeepsTheTextAndAddsOnlyTheNotes()
    {
        var first = Say(1, _items, now: "It is 10:00.");
        var second = Say(3, _items, now: "It is 10:01.");

        first.News.Should().Be("It is 10:00.");
        second.Text.Should().Be(first.Text);
        second.News.Should().Be("It is 10:01.");
        second.Told.Should().ContainSingle().Which.Should().Be(new KeyValuePair<int, string>(1, "It is 10:00."));
    }

    [Fact]
    public void ADoneANewAndADeletedItem_KeepTheTextAndNameOnlyTheChanges()
    {
        var first = Say(1, _items);
        string[] now = [.. Done(5).Skip(1), "[00000099] New\n  [00000100] Part"];

        var second = Say(3, now);

        second.Text.Should().Be(first.Text);
        second.News.Should().EndWith("## Items\nNo longer here: [00000001] Item 1\n[00000005] Item 5 | every day | done today\n[00000099] New\n  [00000100] Part\n\nNow.");
        second.News.Should().NotContain("Item 6");
    }

    [Fact]
    public void AChangeInsideARoutine_NamesTheRoutineAndOnlyTheLinesThatChanged()
    {
        const string head = "[00000200] Night | every day", read = "  [00000201] Read | every day", dishes = "  [00000202] Dishes | every day";
        string[] With(params string[] lines) => [.. _items, string.Join('\n', lines)];
        Say(1, With(head, read, dishes));

        Say(3, With(head, read + " | done today", dishes, "  [00000203] Tea")).News.Should()
            .EndWith($"## Items\n{head}\n{read} | done today\n  [00000203] Tea\n\nNow.").And.NotContain("Dishes");
        Say(5, With(head, read, "  [00000203] Tea")).News.Should().Contain($"## Items\n{head}\n{read}\n  No longer under it: [00000202] Dishes\n");
    }

    [Fact]
    public void AChangeInALongList_TellsOnlyThatChange()
    {
        string[] Day(string head, params string[] tasks) => [.. _items, string.Join("\n  ", tasks.Prepend(head))];
        Say(1, Day("today: 3", "[00000301] Rent | note: Due", "[00000302] Bank", "[00000303] Shop"));

        Say(3, Day("today: 2", "[00000302] Bank", "[00000303] Shop")).News.Should().Be("# What changed in the account\n\n## Items\ntoday: 2\n  No longer under it: [00000301] Rent\n\nNow.");
        Say(5, Day("today: 2", "[00000303] Shop", "[00000302] Bank")).News.Should().Contain("today: 2\n  [00000303] Shop\n  [00000302] Bank", "a new order comes whole");
        Say(7, _items).News.Should().Contain("No longer here: today ([00000303] Shop; [00000302] Bank)");
    }

    [Fact]
    public void AChange_IsToldOnceAndStaysAtItsMessage()
    {
        Say(1, _items);
        var second = Say(3, [.. _items, "[00000099] New"]);
        var third = Say(5, [.. _items, "[00000099] New", "[00000100] Newer"]);

        third.Told[3].Should().Be(second.News).And.Contain("[00000099] New");
        third.News.Should().Contain("[00000100] Newer").And.NotContain("[00000099]");
    }

    [Fact]
    public void AnItemThatGoesBack_IsToldAgain()
    {
        Say(1, _items);
        Say(3, Done(5));
        Say(5, _items).News.Should().Contain("[00000005] Item 5 | every day | planned today, not done");
    }

    [Fact]
    public void AMessageThatFailed_IsToldAgainAtTheSamePlace()
    {
        Say(1, _items);
        var failed = Say(3, Done(5));
        var again = Say(3, Done(5));

        again.News.Should().Be(failed.News);
        again.Told.Keys.Should().Equal(1);
    }

    [Fact]
    public void AConversationThatLostItsFirstMessages_StartsTheAccountAgain()
    {
        Say(1, _items);
        Say(3, Done(5));

        var later = Say(5, Done(5), earlier: [3, 4]);

        later.Text.Should().Contain("[00000005] Item 5 | every day | done today");
        later.Told.Should().BeEmpty();
        later.News.Should().Be("Now.");
    }

    [Fact]
    public void AnotherConversation_UsesTheSameTextAndReadsWhatIsNewSinceThen()
    {
        var first = Say(1, _items);

        var other = AccountText.Write(_person, new(Guid.NewGuid(), 1, new HashSet<int>()), Account(Done(5)), [], ["Now."], _cache);

        other.Text.Should().Be(first.Text);
        other.Told.Should().BeEmpty();
        other.News.Should().Contain("[00000005] Item 5 | every day | done today");
    }

    [Fact]
    public void AConversationThatOnlyTheAppKeeps_ReadsEveryChangeEachTime()
    {
        AccountWords Send(string[] items) => AccountText.Write(_person, null, Account(items), [], ["Now."], _cache);
        Send(_items);
        Send(Done(5));
        Send([.. Done(5), "[00000099] New"]).News.Should().Contain("[00000005] Item 5 | every day | done today").And.Contain("[00000099] New");
    }

    [Fact]
    public void ANewOrderOrManyChanges_WriteTheAccountAgain()
    {
        Say(1, _items);
        string[] moved = [.. _items.Reverse()];
        var words = Say(3, moved);
        words.News.Should().Be("Now.");
        words.Told.Should().BeEmpty();
        words.Text.Should().Contain("## Items\n[00000040] Item 40 | every day | planned today, not done\n[00000039] Item 39");
        words = Say(5, [.. moved.Select(item => item.Replace("planned today, not done", "done today", StringComparison.Ordinal))]);
        words.News.Should().Be("Now.");
        words.Text.Should().Contain("## Items\n[00000040] Item 40 | every day | done today\n");
    }

    [Fact]
    public void ManySmallChangesInOneConversation_WriteTheAccountAgainWithEveryPreparedChange()
    {
        var words = Say(1, _items);
        var order = 1;
        for (var number = 1; words.Told.Count > 0 || number == 1; number++)
        {
            order += 2;
            words = Say(order, [.. _items.Select((item, place) => place < number ? item.Replace("planned today, not done", "done today", StringComparison.Ordinal) : item)], [new("[1] approved and saved: First", false)]);
            number.Should().BeLessThan(_items.Length);
        }
        words.Text.Should().Contain("Item 1 | every day | done today");
        words.News.Should().Contain("First").And.EndWith("Now.");
    }

    [Fact]
    public void APreparedChange_IsToldAgainOnlyWhenItsOutcomeChanges()
    {
        var rent = new PreparedChange("[1] still waits for the approval: Rent", true);
        Say(1, _items);
        Say(3, _items, [rent]).News.Should().Contain("[1] still waits for the approval: Rent");
        Say(5, _items, [rent]).News.Should().Be("Now.");
        Say(7, _items, [new("[1] approved and saved: Rent", false), new("[2] still waits for the approval: Gym", true)]).News.Should()
            .Contain("[1] approved and saved: Rent\n[2] still waits for the approval: Gym");
    }

    [Fact]
    public void ManyLongPreparedChanges_KeepTheNewestAndTheWaitingOnesInFullAndCutTheOlderOnes()
    {
        string old = "[1] approved and saved: Old " + new string('x', 2500), waits = "[2] still waits for the approval: Wait " + new string('x', 2500),
            newest = "[3] approved and saved: New " + new string('x', 2500);

        var lines = Say(1, _items, [new(old, false), new(waits, true), new(newest, false)]).News.Split('\n');

        lines.Should().ContainInOrder(waits, newest);
        lines.Single(line => line.StartsWith("[1]", StringComparison.Ordinal)).Should().EndWith("...").And.HaveLength(203);
    }

    [Fact]
    public void AnotherPerson_NeverReadsThisAccount()
    {
        Say(1, _items);
        AccountText.Write(Guid.NewGuid(), new(_conversation, 1, new HashSet<int>()), Account("[00000200] Other"), [], [], _cache).Text.Should().NotContain("Item 1");
    }
}
