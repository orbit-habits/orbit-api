using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public class BulkNotificationToolTests
{
    private static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value);

    private static List<Notification> Seed(ChatToolPipeline pipeline, int count, Guid? ownerId = null)
    {
        var rows = Enumerable.Range(0, count)
            .Select(i => Notification.Create(ownerId ?? pipeline.User.Id, $"Title {i}", "Body")).ToList();
        pipeline.Notifications.AddRange(rows);
        return rows;
    }

    [Fact]
    public async Task DeleteSelected_EightyIds_SavesOnceAndDeletesEach()
    {
        using var pipeline = new ChatToolPipeline();
        var rows = Seed(pipeline, 80);
        var tool = new DeleteNotificationsTool(pipeline.Mediator);

        var result = await tool.ExecuteAsync(
            Args(new { action = "delete_selected", notification_ids = rows.Select(r => r.Id) }),
            pipeline.User.Id, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        rows.Should().OnlyContain(r => r.IsDeleted);
        await pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MarkRead_EightyIds_SavesOnceAndMarksEach()
    {
        using var pipeline = new ChatToolPipeline();
        var rows = Seed(pipeline, 80);
        var tool = new UpdateNotificationsTool(pipeline.Mediator);

        var result = await tool.ExecuteAsync(
            Args(new { action = "mark_read", notification_ids = rows.Select(r => r.Id) }),
            pipeline.User.Id, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        rows.Should().OnlyContain(r => r.IsRead);
        await pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteSelected_IdOfAnotherAccount_IsRefusedByTheCheckAndNeverDeleted()
    {
        using var pipeline = new ChatToolPipeline();
        var own = Seed(pipeline, 1);
        var foreign = Seed(pipeline, 1, Guid.NewGuid());
        var tool = new DeleteNotificationsTool(pipeline.Mediator);
        var args = Args(new { action = "delete_selected", notification_ids = new[] { own[0].Id, foreign[0].Id } });

        var check = await tool.CheckArgumentsAsync(args, pipeline.User.Id, CancellationToken.None);
        var result = await tool.ExecuteAsync(args, pipeline.User.Id, CancellationToken.None);

        check.IsFailure.Should().BeTrue();
        result.Success.Should().BeTrue("the owned item still applies and the foreign item is reported");
        own[0].IsDeleted.Should().BeTrue();
        foreign[0].IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task MarkRead_UnknownId_ReportsThatItemAndMarksTheRest()
    {
        using var pipeline = new ChatToolPipeline();
        var rows = Seed(pipeline, 2);
        var tool = new UpdateNotificationsTool(pipeline.Mediator);
        var unknown = Guid.NewGuid();

        var result = await tool.ExecuteAsync(
            Args(new { action = "mark_read", notification_ids = new[] { rows[0].Id, unknown, rows[1].Id } }),
            pipeline.User.Id, CancellationToken.None);

        result.Success.Should().BeTrue();
        rows.Should().OnlyContain(r => r.IsRead);
        JsonSerializer.Serialize(result.Payload).Should().Contain(unknown.ToString()).And.Contain("not found");
        await pipeline.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteSelected_OnlyUnknownIds_FailsWithoutSaving()
    {
        using var pipeline = new ChatToolPipeline();
        var tool = new DeleteNotificationsTool(pipeline.Mediator);

        var result = await tool.ExecuteAsync(
            Args(new { action = "delete_selected", notification_ids = new[] { Guid.NewGuid() } }),
            pipeline.User.Id, CancellationToken.None);

        result.Success.Should().BeFalse();
        await pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task DeleteSelectedAndMarkRead_EmptyOrOverTheMaximum_AreRefusedWhole(int count)
    {
        using var pipeline = new ChatToolPipeline();
        var rows = Seed(pipeline, count);
        var ids = rows.Select(r => r.Id).ToList();

        var deleted = await new DeleteNotificationsTool(pipeline.Mediator).ExecuteAsync(
            Args(new { action = "delete_selected", notification_ids = ids }), pipeline.User.Id, CancellationToken.None);
        var read = await new UpdateNotificationsTool(pipeline.Mediator).ExecuteAsync(
            Args(new { action = "mark_read", notification_ids = ids }), pipeline.User.Id, CancellationToken.None);

        deleted.Success.Should().BeFalse();
        read.Success.Should().BeFalse();
        rows.Should().OnlyContain(r => !r.IsDeleted && !r.IsRead);
        await pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteSelected_OneHundredIds_Pass()
    {
        using var pipeline = new ChatToolPipeline();
        var rows = Seed(pipeline, 100);

        var result = await new DeleteNotificationsTool(pipeline.Mediator).ExecuteAsync(
            Args(new { action = "delete_selected", notification_ids = rows.Select(r => r.Id) }),
            pipeline.User.Id, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        rows.Should().OnlyContain(r => r.IsDeleted);
    }

    [Fact]
    public void Schemas_ListNotificationIdsWithAMaximumOfOneHundred()
    {
        using var pipeline = new ChatToolPipeline();

        foreach (var schema in new[]
                 {
                     new UpdateNotificationsTool(pipeline.Mediator).GetParameterSchema(),
                     new DeleteNotificationsTool(pipeline.Mediator).GetParameterSchema()
                 })
        {
            var ids = JsonSerializer.SerializeToElement(schema).GetProperty("properties").GetProperty("notification_ids");
            ids.GetProperty("maxItems").GetInt32().Should().Be(100);
        }
    }
}
