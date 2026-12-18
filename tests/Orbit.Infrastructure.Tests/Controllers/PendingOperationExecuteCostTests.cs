using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Validators;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

public class PendingOperationExecuteCostTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAccountChanges_ReadsTheDatabaseAsOftenAsOnePreview(bool isCurrent)
    {
        var user = User.Create("Eval", "eval@example.com").Value;
        var userId = user.Id;
        var counter = new CountingDbCommandInterceptor();
        using var database = new SqliteOrbitDbContextFactory(counter);
        var habits = Enumerable.Range(0, 6).Select(_ => Habit.Create(
            new HabitCreateParams(HabitSchedule.Recurring, userId, "Water", FrequencyUnit.Day, 1, new(2026, 12, 17))).Value).ToArray();
        database.Context.Users.Add(user);
        database.Context.Habits.AddRange(habits);
        await database.Context.SaveChangesAsync();
        var previewer = new PendingOperationChangePreviewer(new GenericRepository<Habit>(database.Context),
            new GenericRepository<Goal>(database.Context), new GenericRepository<Tag>(database.Context),
            Substitute.For<IUserDateService>(), new AiToolRegistry([]));
        var members = new List<PendingAgentOperationExecution>
        {
            await MemberAsync("bulk_delete_habits", new { habit_ids = habits.Take(2).Select(habit => habit.Id) }),
            await MemberAsync("bulk_update_habits",
                new { items = habits.Skip(2).Select(habit => new { habit_id = habit.Id, updates = new { title = "Water - 1.18L" } }) })
        };
        var arguments = AccountChangeSet.BuildArguments(members);
        counter.Reset();
        var preview = (await previewer.PreviewAsync(userId, AccountChangeSet.OperationName, arguments)).Value!;
        var onePreview = counter.CommandCount;
        var id = Guid.NewGuid();
        var store = Substitute.For<IPendingAgentOperationStore>();
        store.GetExecution(userId, id).Returns(new PendingAgentOperationExecution(id, AccountChangeSet.CapabilityId,
            AccountChangeSet.OperationName, arguments, AgentExecutionSurface.Chat,
            AgentConfirmationRequirement.FreshConfirmation,
            PreviewFingerprint: isCurrent ? preview.PreviewFingerprint : "changed"));
        store.Confirm(userId, id).Returns(new PendingAgentOperationConfirmation(id, "agc_token", DateTime.UtcNow.AddMinutes(5)));
        var executor = Substitute.For<IAgentOperationExecutor>();
        executor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AgentExecuteOperationResponse(new AgentOperationResult(AccountChangeSet.OperationName,
                AccountChangeSet.OperationName, AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation,
                AgentOperationStatus.Succeeded)));
        var controller = new AiController(Substitute.For<IAgentCatalogService>(), Substitute.For<IAgentPolicyEvaluator>(),
            new AgentPendingStores(store, Substitute.For<IPendingClarificationStore>()),
            Substitute.For<IAgentStepUpService>(), Substitute.For<IAgentAuditService>(), executor,
            new PendingOperationRevisionService(store, previewer, new RevisePendingOperationRequestValidator(),
                new AiToolRegistry([])),
            new ResolveClarificationRequestValidator(), SameTitleDetailWriters.NoHabits())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"))
                }
            }
        };
        counter.Reset();

        var result = await controller.ExecutePendingOperation(id, new("agc_token"), default);

        result.Should().BeOfType(isCurrent ? typeof(OkObjectResult) : typeof(ConflictObjectResult));
        onePreview.Should().BePositive();
        counter.CommandCount.Should().Be(onePreview);

        async Task<PendingAgentOperationExecution> MemberAsync(string operationId, object values)
        {
            var json = JsonSerializer.SerializeToElement(values);
            var member = (await previewer.PreviewAsync(userId, operationId, json)).Value!;
            return new(Guid.NewGuid(), operationId, operationId, json, AgentExecutionSurface.Chat,
                AgentConfirmationRequirement.FreshConfirmation, PreviewFingerprint: member.PreviewFingerprint);
        }
    }
}
