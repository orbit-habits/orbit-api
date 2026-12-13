using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Tools.Implementations;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class BulkUpdateHabitsToolRevisionTests
{
    [Fact]
    public async Task RevisedItems_ExecutesOnlySelectedHabitWithEditedValue()
    {
        using var pipeline = new ChatToolPipeline();
        var userId = pipeline.User.Id;
        var selected = HabitToolTestFactory.CreateHabit(userId, "Selected");
        var removed = HabitToolTestFactory.CreateHabit(userId, "Removed");
        pipeline.Habits.AddRange([selected, removed]);
        var (selectedId, removedId) = (selected.Id, removed.Id);
        var args = JsonDocument.Parse($$$"""
            {"filter":{"habit_ids":["{{{selectedId}}}","{{{removedId}}}"]},"updates":{"emoji":"OLD"},"revised_items":[{"habit_id":"{{{selectedId}}}","updates":{"emoji":"✅"}}]}
            """).RootElement.Clone();

        var result = await new BulkUpdateHabitsTool(pipeline.Mediator)
            .ExecuteAsync(args, userId, CancellationToken.None);

        result.Success.Should().BeTrue();
        selected.Emoji.Should().Be("✅");
        removed.Emoji.Should().BeNull();
    }
}
