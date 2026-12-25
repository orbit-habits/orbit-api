using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Loop;
using Orbit.Application.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

/// <summary>An app from before the parts reads each card in a field of its own. An app that cannot read the card gets words.</summary>
public sealed class CardFieldNegotiationTests
{
    private static readonly AgentClientContext EveryCard = new(SupportsHabitListCard: true, SupportsGoalListCard: true, SupportsMetricsCard: true,
        SupportsDaySummaryCard: true, SupportsStreakCard: true, SupportsCalendarCard: true, SupportsRecordListCard: true, SupportsAccountRowsCard: true,
        SupportsHabitListDoneStatus: true);
    private static readonly Dictionary<string, object> Cards = new()
    {
        ["habitList"] = new HabitListCard("all", [new HabitListCardItem("1", "Read", null, 0, false, "done")]),
        ["goalList"] = new GoalListCard([new GoalListCardItem("1", "Books", 2, 20, "books", null)]),
        ["metrics"] = new MetricsCard("month", 50, 5, 10, 4, 2, 3, true, "progress"),
        ["daySummary"] = new DaySummaryCard(new(2026, 10, 14), 4, 2, 50, 0, 3),
        ["streak"] = new StreakCard(3, 9, 2, 120, 200, new(2026, 10, 13), false, [], []),
        ["calendar"] = new CalendarCard([new CalendarCardEvent("Dentist", "2026-10-14T09:00:00", null, false)], null),
        ["recordList"] = new RecordListCard("tags", 0, []),
        ["accountRows"] = new AccountRowsCard("profile", [])
    };

    public static TheoryData<string> Kinds => [.. Cards.Keys];

    private static ChatResponse Send(AgentClientContext? client, string[] flags, params ChatResponsePart[] parts) =>
        ChatResponseNegotiation.ForClient(new("Here it is.\n\nAll text", [], Parts: parts), client, flags);

    private static object?[] Fields(ChatResponse response) =>
        [response.HabitList, response.GoalList, response.MetricsCard, response.DaySummary, response.Streak, response.Calendar, response.RecordLists?[0], response.AccountRows];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AnOldAppThatReadsTheCard_GetsItInItsOwnField(string kind)
    {
        var response = Send(EveryCard, [], new ChatTextPart("Here it is."), new ChatBlockPart(kind, Cards[kind]));

        Fields(response).OfType<object>().Should().ContainSingle().Which.Should().BeSameAs(Cards[kind]);
        response.AiMessage.Should().Be("Here it is.");
        response.Parts.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AnOldAppThatDoesNotReadTheCard_GetsWords(string kind)
    {
        var response = Send(null, [], new ChatTextPart("Here it is."), new ChatBlockPart(kind, Cards[kind]));

        Fields(response).Should().OnlyContain(field => field == null);
        response.AiMessage.Should().StartWith("Here it is.").And.NotBe("Here it is.");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AnAppWithParts_GetsThePartAndNoField(string kind)
    {
        var response = Send(EveryCard with { SupportsParts = true, PartKinds = [kind] }, [], new ChatTextPart("Here it is."), new ChatBlockPart(kind, Cards[kind]));

        Fields(response).Should().OnlyContain(field => field == null);
        response.Parts!.Select(part => part is ChatBlockPart block ? block.Kind : "text").Should().Equal("text", kind);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AnAppWithPartsThatDoesNotNameTheKind_GetsATextPart(string kind)
    {
        var response = Send(EveryCard with { SupportsParts = true, PartKinds = ["other"] }, [], new ChatBlockPart(kind, Cards[kind]));

        response.Parts.Should().ContainSingle().Which.Should().BeOfType<ChatTextPart>().Which.Text.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("metrics", FeatureFlagKeys.AiPeriodBlocksDisabled)]
    [InlineData("streak", FeatureFlagKeys.AiStatusBlocksDisabled)]
    [InlineData("calendar", FeatureFlagKeys.AiStatusBlocksDisabled)]
    [InlineData("recordList", FeatureFlagKeys.AiRecordListsDisabled)]
    [InlineData("accountRows", FeatureFlagKeys.AiAccountRowsDisabled)]
    public void AFlagThatStopsTheCard_StopsItForAnOldAppAlso(string kind, string flag) =>
        Fields(Send(EveryCard, [flag], new ChatBlockPart(kind, Cards[kind]))).Should().OnlyContain(field => field == null);

    [Fact]
    public void ASecondCardOfTheSameKind_ComesAsWords()
    {
        var second = new HabitListCard("all", [new HabitListCardItem("2", "Run", null, 0, false, "none")]);

        var response = Send(EveryCard, [], new ChatBlockPart("habitList", Cards["habitList"]), new ChatBlockPart("habitList", second));

        response.HabitList!.Items.Should().ContainSingle().Which.Title.Should().Be("Read");
        response.AiMessage.Should().Contain("Run").And.NotContain("Read");
    }

    [Fact]
    public void AnAppThatDoesNotReadTheDoneState_GetsARowWithNoState() =>
        Send(EveryCard with { SupportsHabitListDoneStatus = null }, [], new ChatBlockPart("habitList", Cards["habitList"])).HabitList!.Items[0].Status.Should().Be("none");

    [Fact]
    public void AChart_IsATableForAnAppThatDoesNotDrawIt()
    {
        var chart = new ChatBlockPart("chart", new ChartCard("bar", "Pages", null, [new("Mon", 1), new("Tue", 2)]));

        Send(EveryCard, [], chart).AiMessage.Should().Contain("| Mon | 1 |");
        Send(new(SupportsParts: true, PartKinds: ["chart"]), [], chart).Parts.Should().Equal(chart);
    }
}
