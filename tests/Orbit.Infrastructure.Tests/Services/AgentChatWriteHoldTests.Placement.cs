#pragma warning disable OPENAI001

using System.Text.Json;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Chat.Validators;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Api.Controllers;

namespace Orbit.Infrastructure.Tests.Services;

public partial class AgentChatWriteHoldTests
{
    [Theory]
    [InlineData("checklist_item", false)]
    [InlineData("new_parent", false)]
    [InlineData("checklist_item", true)]
    [InlineData("new_parent", true)]
    public async Task PlacementApproval_RequiresSupportOnRevisionConfirmationAndExecution(string placement, bool compound)
    {
        var today = new DateOnly(2026, 10, 1);
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _userId, "Morning routine",
            FrequencyUnit.Day, 1, today, ChecklistItems: [new("Coffee", true)])).Value;
        _dbContext.Habits.Add(parent);
        await _dbContext.SaveChangesAsync();
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(today);
        var gate = Substitute.For<IPayGateService>();
        gate.CanCreateHabits(_userId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        var work = new UnitOfWork(_dbContext, new DatabaseConnectionSettings());
        var mediator = Orbit.Tests.Shared.HabitToolCommandMediator.Create(new GenericRepository<Habit>(_dbContext),
            new GenericRepository<Tag>(_dbContext), new GenericRepository<Goal>(_dbContext), dates, gate, work,
            configureTransactions: false, creation: HabitCreationServices.Over(_dbContext, work, dates));
        var tools = new AiToolRegistry([new CreateSubHabitTool(mediator)]);
        var previewer = new PendingOperationChangePreviewer(new GenericRepository<Habit>(_dbContext),
            new GenericRepository<Goal>(_dbContext), new GenericRepository<Tag>(_dbContext), dates, tools);
        var executor = CreateExecutor(tools, previewer);
        var client = new AgentClientContext(SupportsPendingOperationPlacement: true);
        var held = await executor.ExecuteAsync(new(_userId, "create_sub_habit",
            JsonSerializer.SerializeToElement(new { title = "Stretch", parent_habit_id = parent.Id, frequency_unit = "Day", placement }),
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, ClientContext: client));
        var pending = held.PendingOperation!;
        pending.Items!.Single().Placement!.Selected.Should().Be(placement);
        if (compound)
        {
            var arguments = AccountChangeSet.BuildArguments([_pendingOperationStore.GetExecution(_userId, pending.Id)!]);
            var preview = (await previewer.PreviewAsync(_userId, AccountChangeSet.OperationName, arguments, clientContext: client)).Value!;
            arguments = preview.ExecutionArguments!.Value;
            var fingerprint = AgentOperationFingerprint.Compute(AccountChangeSet.OperationName, arguments.GetRawText());
            pending = _pendingOperationStore.Create(_userId, _catalogService.GetCapability(AccountChangeSet.CapabilityId)!,
                AccountChangeSet.OperationName, arguments.GetRawText(), "Review account changes", fingerprint, AgentExecutionSurface.Chat);
            _pendingOperationStore.Revise(_userId, pending.Id, fingerprint, arguments.GetRawText(), fingerprint, preview.PreviewFingerprint!).Should().BeTrue();
            pending = pending with { Items = preview.Items, PreviewFingerprint = preview.PreviewFingerprint };
        }
        var revisions = new PendingOperationRevisionService(_pendingOperationStore, previewer, new RevisePendingOperationRequestValidator(), tools);
        var stored = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        var legacy = new AgentClientContext(SupportsParts: true, SupportsPendingOperationChanges: true);
        (await revisions.ApprovalErrorAsync(_userId, stored, default, legacy)).Should().Be("placement_not_supported");
        var revision = await revisions.ReviseAsync(_userId, pending.Id,
            new(pending.PreviewFingerprint!, pending.Items!.Select(item => new RevisedPendingOperationItem(item.ItemId)).ToArray(), legacy), default);
        revision.IsSuccess.Should().BeFalse();
        revision.Error.Should().Be("placement_not_supported");
        var controller = new AiController(_catalogService, _policyEvaluator,
            new AgentPendingStores(_pendingOperationStore, Substitute.For<IPendingClarificationStore>()),
            Substitute.For<IAgentStepUpService>(), Substitute.For<IAgentAuditService>(), executor, revisions,
            new ResolveClarificationRequestValidator(), SameTitleDetailWriters.NoHabits())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _userId.ToString())], "Test"))
                }
            }
        };
        (await controller.ConfirmPendingOperation(pending.Id, default)).Should().BeOfType<BadRequestObjectResult>();
        var confirmation = (await controller.ConfirmPendingOperation(pending.Id, default,
            JsonSerializer.Serialize(client, JsonSerializerOptions.Web))).Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AiController.ConfirmPendingOperationResponse>().Which;
        (await controller.ExecutePendingOperation(pending.Id, new(confirmation.ConfirmationToken), default))
            .Should().BeOfType<BadRequestObjectResult>();
        var denied = await executor.ExecuteAsync(new(_userId, stored.OperationId, stored.Arguments,
            stored.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));
        denied.Operation.Status.Should().Be(AgentOperationStatus.Denied);
        denied.Operation.PolicyReason.Should().Be("placement_not_supported");
        _dbContext.Habits.Should().ContainSingle(habit => habit.Id == parent.Id);
        _dbContext.Habits.Single(habit => habit.Id == parent.Id).ChecklistItems.Should().ContainSingle();
        var approved = (await controller.ExecutePendingOperation(pending.Id, new(confirmation.ConfirmationToken, client), default))
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AgentExecuteOperationResponse>().Which;
        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, approved.Operation.PolicyReason);
        if (placement == "checklist_item")
            _dbContext.Habits.Single(habit => habit.Id == parent.Id).ChecklistItems.Select(item => item.Text).Should().Equal("Coffee", "Stretch");
        else
            _dbContext.Habits.Should().ContainSingle(habit => habit.Title == "Stretch" && habit.ParentHabitId == null);
    }
}
