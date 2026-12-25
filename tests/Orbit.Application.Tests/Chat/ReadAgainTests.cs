using FluentAssertions;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public class ReadAgainTests
{
    private static ChatHistoryMessage[] Messages(int first, int count, int length = 10) =>
        [.. Enumerable.Range(first, count).Select(order => new ChatHistoryMessage(order % 2 == 1 ? "user" : "assistant", new string('x', length)) { Order = order })];

    private static (int First, int Last)? Read(ChatHistoryMessage[] history) =>
        ProcessUserChatCommandHandler.ReadAgain(history) is { Count: > 0 } read ? (read[0].Order, read[^1].Order) : null;

    [Theory]
    [InlineData(1, 40, 1)]
    [InlineData(3, 40, 11)]
    [InlineData(9, 40, 11)]
    [InlineData(11, 40, 11)]
    [InlineData(13, 40, 21)]
    public void TheStart_StaysForTenMessages(int first, int count, int start) =>
        Read(Messages(first, count)).Should().Be((start, first + count - 1));

    [Theory]
    [InlineData(20, 1)]
    [InlineData(24, 1)]
    [InlineData(26, 11)]
    [InlineData(34, 11)]
    [InlineData(36, 21)]
    public void LongMessages_LeaveInTheSameSteps(int count, int start) => Read(Messages(1, count, 1000)).Should().Be((start, count));

    [Fact]
    public void TenMessagesThatDoNotFit_KeepTheNewestOnes() => Read(Messages(1, 10, 4000)).Should().Be((5, 10));

    [Fact]
    public void MessagesThatOnlyTheAppKeeps_LeaveOneByOne()
    {
        var history = Messages(1, 30, 1000).Select(message => message with { Order = 0 }).ToArray();
        ProcessUserChatCommandHandler.ReadAgain(history).Should().HaveCount(24);
    }

    [Fact]
    public void NoMessage_ReadsNothing() => ProcessUserChatCommandHandler.ReadAgain([]).Should().BeEmpty();
}
