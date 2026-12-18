using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Tests.Services;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BulkConversationRoundTripTests
{
    [Fact]
    public async Task DeleteConversations_EightyItemsCostTheSameReadsAndDeletesAsTenPlusOneCleanupRowEach()
    {
        var small = await DeleteConversations(10);
        var large = await DeleteConversations(80);

        large.Selects.Should().Be(small.Selects);
        (large.Writes - small.Writes).Should().Be(70);
        large.Deleted.Should().Be(80);
        large.ForeignTurns.Should().Be(1);
        large.NotFound.Should().Be(1);
    }

    private static async Task<(int Selects, int Writes, int Deleted, int ForeignTurns, int NotFound)> DeleteConversations(int count)
    {
        var counter = new CountingDbCommandInterceptor();
        using var fixture = new ConversationTurnRecorderTests.Fixture(interceptor: counter);
        var db = fixture.Db;
        var other = User.Create("Other", "other-conversations@example.com").Value;
        db.Users.Add(other);
        var mine = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();
        var foreign = Guid.NewGuid();
        foreach (var id in mine)
            db.ConversationTurns.Add(ConversationTurn.Create(fixture.User.Id, Guid.NewGuid(), "user", DateTime.UtcNow, null, "Hello", "[]", conversationId: id, turnOrder: 1).Value);
        db.ConversationTurns.Add(ConversationTurn.Create(other.Id, Guid.NewGuid(), "user", DateTime.UtcNow, null, "Hello", "[]", conversationId: foreign, turnOrder: 1).Value);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var handler = new DeleteConversationsCommandHandler(fixture.Store);
        counter.Reset();

        var result = await handler.Handle(new(fixture.User.Id, [.. mine, foreign]), default);

        var selects = counter.SelectCommandCount;
        var writes = counter.WriteCommandCount;
        await fixture.Storage.Received(count).DeleteConversationObjectsAsync(fixture.User.Id, Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
        return (selects, writes, await db.ConversationTurns.CountAsync(turn => turn.UserId == fixture.User.Id) == 0 ? count : 0,
            await db.ConversationTurns.CountAsync(turn => turn.UserId == other.Id),
            result.Value.Results.Count(item => item.Status == "not_found"));
    }

    [Fact]
    public async Task DeleteMany_EmptyList_RunsNoWrite()
    {
        var counter = new CountingDbCommandInterceptor();
        using var fixture = new ConversationTurnRecorderTests.Fixture(interceptor: counter);
        counter.Reset();

        (await fixture.Store.DeleteManyAsync(fixture.User.Id, [], default)).Should().BeEmpty();
        counter.WriteCommandCount.Should().Be(0);
    }
}
