using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Chat.Validators;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Services;

public partial class AgentChatWriteHoldTests
{
    [Fact]
    public async Task HoldDeleteTag_ByNameStart_StoresTheListOfTheTagsThatThePreviewShows()
    {
        var tags = Enumerable.Range(0, 3).Select(i => Tag.Create(_userId, $"Tag{i}", "#112233").Value).ToList();
        _dbContext.Tags.AddRange([.. tags, Tag.Create(_userId, "Other", "#112233").Value]);
        await _dbContext.SaveChangesAsync();
        var tools = new AiToolRegistry([new DeleteTagTool(null!)]);
        var previewer = new PendingOperationChangePreviewer(new GenericRepository<Habit>(_dbContext),
            new GenericRepository<Goal>(_dbContext), new GenericRepository<Tag>(_dbContext), Substitute.For<IUserDateService>(),
            tools, destructivePreviewer: new DestructiveOperationPreviewer(_dbContext));
        var arguments = JsonSerializer.SerializeToElement(new { filter = new { name_starts_with = "Tag" } });

        var held = await CreateExecutor(tools, previewer).ExecuteAsync(new AgentExecuteOperationRequest(_userId, "delete_tag",
            arguments, AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, IncludeChangePreview: true));

        var pending = held.PendingOperation!;
        pending.Items.Should().HaveCount(3);
        var execution = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        execution.Arguments.TryGetProperty("filter", out _).Should().BeFalse();
        execution.Arguments.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("tag_id").GetString())
            .Should().BeEquivalentTo(tags.Select(tag => tag.Id.ToString()));
        var revisions = new PendingOperationRevisionService(_pendingOperationStore, previewer,
            new RevisePendingOperationRequestValidator(), tools);
        (await revisions.IsCurrentAsync(_userId, execution, default)).Should().BeTrue();
    }

    [Fact]
    public async Task ReviseDeleteTag_KeepingTwoOfThree_RewritesTheItemsAndKeepsThePreviewCurrent()
    {
        var tags = Enumerable.Range(0, 3).Select(i => Tag.Create(_userId, $"Tag{i}", "#112233").Value).ToList();
        _dbContext.Tags.AddRange(tags);
        await _dbContext.SaveChangesAsync();
        var tools = new AiToolRegistry([new StubTool("delete_tag")]);
        var previewer = new PendingOperationChangePreviewer(new GenericRepository<Habit>(_dbContext),
            new GenericRepository<Goal>(_dbContext), new GenericRepository<Tag>(_dbContext), Substitute.For<IUserDateService>(),
            tools, destructivePreviewer: new DestructiveOperationPreviewer(_dbContext));
        var executor = CreateExecutor(tools, previewer);
        var arguments = JsonSerializer.SerializeToElement(new { items = tags.Select(tag => new { tag_id = tag.Id }) });
        var held = await executor.ExecuteAsync(new AgentExecuteOperationRequest(_userId, "delete_tag",
            arguments, AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, IncludeChangePreview: true));
        var pending = held.PendingOperation!;
        pending.Items.Should().HaveCount(3);
        var revisions = new PendingOperationRevisionService(_pendingOperationStore, previewer,
            new RevisePendingOperationRequestValidator(), tools);

        var result = await revisions.ReviseAsync(_userId, pending.Id,
            new RevisePendingOperationRequest(pending.PreviewFingerprint!, [new(pending.Items![0].ItemId), new(pending.Items[1].ItemId)]), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Preview!.Items.Should().HaveCount(2);
        var execution = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        execution.Arguments.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("tag_id").GetString())
            .Should().BeEquivalentTo(pending.Items.Take(2).Select(item => item.ItemId));
        (await revisions.IsCurrentAsync(_userId, execution, default)).Should().BeTrue();
    }
}
