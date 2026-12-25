using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Goals.Commands;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    [Fact]
    public async Task DeleteAndRename_ShareOneApproval()
    {
        var parents = ParentAccount("en");
        UseRealUpdates();
        _mediator.Send(Arg.Any<DeleteHabitCommand>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        ScriptToolCalls(
            new("update_habit", "rename", JsonSerializer.SerializeToElement(new { habit_id = parents[0].Id, title = "After Lunch" })),
            new("delete_habit", "delete", JsonSerializer.SerializeToElement(new { habit_id = parents[1].Id })));

        var result = await CreateHandler().Handle(new(_userId, "Rename Post Lunch to After Lunch and delete Before Bed"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var preview = result.Value.PendingOperations.Should().ContainSingle().Which;
        preview.Items.Should().HaveCount(2);
        var approved = await ApproveAsync(preview.Id);
        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, approved.Operation.PolicyReason);
        parents[0].Title.Should().Be("After Lunch");
        await _mediator.Received(1).Send(Arg.Is<DeleteHabitCommand>(command => command.HabitId == parents[1].Id),
            Arg.Any<CancellationToken>());
    }

    private IEnumerable<string> MemberKinds(Guid pendingId)
    {
        var stored = _pendingOperationStore.GetExecution(_userId, pendingId)!;
        stored.OperationId.Should().Be(AccountChangeSet.OperationName);
        return AccountChangeSet.Read(stored.Arguments)!.Select(member => member.OperationId);
    }

    private void UseRealUpdates()
    {
        _unitOfWork.PassThroughTransactions<Result<string>>();
        var update = new UpdateHabitCommandHandler(_habitRepo, Substitute.For<IGenericRepository<SentReminder>>(),
            _goalRepo, _payGate, Substitute.For<IGoalCompletionService>(), _userDateService, _unitOfWork, _flagCache, _tagRepo,
            Substitute.For<IAppConfigService>());
        _mediator.Send(Arg.Any<UpdateHabitFieldsCommand>(), Arg.Any<CancellationToken>())
            .Returns(call => update.Handle(call.Arg<UpdateHabitFieldsCommand>(), call.Arg<CancellationToken>()));
    }

    private void ScriptToolCalls(params AiToolCall[] calls)
    {
        ScriptToolCall("{}", calls[0].Name);
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = [.. calls], ConversationContext = new() }));
    }

    private Task<AgentExecuteOperationResponse> ApproveAsync(Guid pendingId)
    {
        var stored = _pendingOperationStore.GetExecution(_userId, pendingId)!;
        var confirmation = _pendingOperationStore.Confirm(_userId, pendingId)!;
        return _executor.ExecuteAsync(new(_userId, stored.OperationId, stored.Arguments,
            stored.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));
    }
}
