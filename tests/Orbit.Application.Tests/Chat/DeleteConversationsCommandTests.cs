using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;

namespace Orbit.Application.Tests.Chat;

public class DeleteConversationsCommandTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    [Fact]
    public async Task Handle_OneCallToTheStore_ReportsEachItemInOrder()
    {
        var found = Guid.NewGuid();
        var missing = Guid.NewGuid();
        var store = Substitute.For<IConversationTurnRecorder>();
        store.DeleteManyAsync(UserId, Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>()).Returns([found]);

        var result = await new DeleteConversationsCommandHandler(store).Handle(new(UserId, [found, missing]), default);

        result.Value.Results.Select(item => (item.Index, item.ConversationId, item.Status))
            .Should().Equal((0, found, "success"), (1, missing, "not_found"));
        await store.Received(1).DeleteManyAsync(UserId, Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>());
        await store.DidNotReceiveWithAnyArgs().DeleteAsync(default, default);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void Validator_AcceptsOneToOneHundredIds(int count, bool valid)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();

        new DeleteConversationsCommandValidator().Validate(new DeleteConversationsCommand(UserId, ids)).IsValid.Should().Be(valid);
    }
}
