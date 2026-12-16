using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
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
    public async Task ReviseDeleteTemplates_KeepingTwoOfThree_RewritesTheTemplatesAndKeepsThePreviewCurrent()
    {
        var templates = Enumerable.Range(0, 3).Select(i => ChecklistTemplate.Create(_userId, $"Template {i}", ["a"]).Value).ToList();
        _dbContext.ChecklistTemplates.AddRange(templates);
        await _dbContext.SaveChangesAsync();
        var tools = new AiToolRegistry([new StubTool("delete_checklist_template")]);
        var previewer = new PendingOperationChangePreviewer(new GenericRepository<Habit>(_dbContext),
            new GenericRepository<Goal>(_dbContext), new GenericRepository<Tag>(_dbContext), Substitute.For<IUserDateService>(),
            tools, destructivePreviewer: new DestructiveOperationPreviewer(_dbContext));
        var executor = CreateExecutor(tools, previewer);
        var arguments = JsonSerializer.SerializeToElement(new { templates = templates.Select(t => new { template_id = t.Id }) });
        var held = await executor.ExecuteAsync(new AgentExecuteOperationRequest(_userId, "delete_checklist_template",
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
        execution.Arguments.GetProperty("templates").EnumerateArray().Select(item => item.GetProperty("template_id").GetString())
            .Should().BeEquivalentTo(pending.Items.Take(2).Select(item => item.ItemId));
        (await revisions.IsCurrentAsync(_userId, execution, default)).Should().BeTrue();
    }
}
