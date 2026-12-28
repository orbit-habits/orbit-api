using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Validators;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    private const string OwnerParentRequest = "Post lunch: take vitamin D (once a week) Before bed: take rovustatina (everyday)";

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ExistingParents_SingleCreateApprovalSavesThePreviewedChild(string language)
    {
        var parents = ParentAccount(language);
        parents[0].UpdateChecklist([new("Coffee", true)]);
        ScriptToolCall(JsonSerializer.Serialize(new { parent_habit_id = parents[0].Id, title = "Take vitamin D", frequency_unit = "Week", frequency_quantity = 1, due_time = "13:00", emoji = "💊" }), "create_sub_habit");
        var held = await CreateHandler().Handle(new(_userId, "Post lunch: take vitamin D (once a week)"), default);
        var pending = held.Value.PendingOperations.Should().ContainSingle().Which;
        pending.Items!.Single().Fields.Should().Contain(field => field.Field == "parent_habit_id" && field.NewValue == "Post Lunch");
        pending.Items!.Single().FieldOptions.Should().BeNull();

        var execution = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        var confirmation = _pendingOperationStore.Confirm(_userId, pending.Id)!;
        var approved = await _executor.ExecuteAsync(new(_userId, execution.OperationId, execution.Arguments,
            execution.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));

        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded);
        await _habitRepo.Received(1).AddAsync(Arg.Is<Habit>(habit => habit.ParentHabitId == parents[0].Id
            && habit.Title == "Take vitamin D" && habit.FrequencyUnit == FrequencyUnit.Week
            && habit.FrequencyQuantity == 1 && habit.DueTime == new TimeOnly(13, 0) && habit.Emoji == "💊"), Arg.Any<CancellationToken>());
        parents[0].ChecklistItems.Should().ContainSingle(item => item.Text == "Coffee" && item.IsChecked);
    }

    [Theory]
    [InlineData("en", "Create habits: Read and Stretch every day.")]
    [InlineData("pt-BR", "Crie hábitos: Read e Stretch todo dia.")]
    [InlineData("en", "Unknown routine: Read and Stretch every day.")]
    public async Task ExistingParents_UnmatchedHeadingDefaultsToAnApprovableRoot(string language, string message)
    {
        ParentAccount(language);
        ScriptToolCall("""{"habits":[{"title":"Read","frequency_unit":"Day","frequency_quantity":1},{"title":"Stretch","frequency_unit":"Day","frequency_quantity":1}]}""", "bulk_create_habits");
        var held = await CreateHandler().Handle(new(_userId, message), default);
        var pending = held.Value.PendingOperations.Should().ContainSingle().Which;

        pending.Items.Should().OnlyContain(item => item.ValidationErrors == null || item.ValidationErrors.Count == 0);
        var revisionService = ParentRevisionService();
        (await revisionService.CanApproveAsync(_userId, _pendingOperationStore.GetExecution(_userId, pending.Id)!, default)).Should().BeTrue();
        pending.Items.Should().OnlyContain(item => item.Fields.Any(field => field.Field == "parent_habit_id"
            && field.ProposedValue.HasValue && field.ProposedValue.Value.ValueKind == JsonValueKind.Null && field.IsEditable));
    }

    [Fact]
    public async Task ExistingParents_FreshnessTracksOnlyTheParentOfTheChange()
    {
        var parents = ParentAccount("en");
        ScriptToolCall(JsonSerializer.Serialize(new { habits = new[] { new { title = "Take vitamin D", parent_habit_id = parents[0].Id, frequency_unit = "Week", frequency_quantity = 1 } } }), "bulk_create_habits");
        var held = await CreateHandler().Handle(new(_userId, "Post lunch: take vitamin D (once a week)"), default);
        var pending = held.Value.PendingOperations.Should().ContainSingle().Which;
        var execution = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        var service = ParentRevisionService();
        (await service.IsCurrentAsync(_userId, execution, default)).Should().BeTrue();

        parents[1].Update(new HabitUpdateParams(HabitSchedule.Recurring, "Unrelated routine renamed", parents[1].Description,
            parents[1].FrequencyUnit, parents[1].FrequencyQuantity, parents[1].Days.ToArray(), parents[1].IsBadHabit, parents[1].NextDueDate))
            .IsSuccess.Should().BeTrue();
        (await service.IsCurrentAsync(_userId, execution, default)).Should().BeTrue();

        var dependency = parents[0];
        dependency.Update(new HabitUpdateParams(dependency.Schedule, dependency.Title, "Changed parent description",
            dependency.FrequencyUnit, dependency.FrequencyQuantity, dependency.Days.ToArray(), dependency.IsBadHabit, dependency.NextDueDate))
            .IsSuccess.Should().BeTrue();
        (await service.IsCurrentAsync(_userId, execution, default)).Should().BeFalse();
    }

    [Theory]
    [InlineData("en", OwnerParentRequest)]
    [InlineData("pt-BR", "Post lunch: tomar vitamina D (uma vez por semana) Before bed: tomar rovustatina (todo dia)")]
    public async Task ExistingParents_SeparateModelCallsShareOneApprovalWithIndependentSchedules(string language, string message)
    {
        var parents = ParentAccount(language);
        var vitamin = language == "en" ? "Take vitamin D" : "Tomar vitamina D";
        var statin = language == "en" ? "Take rovustatina" : "Tomar rovustatina";
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse
            {
                ToolCalls =
            [
                new("create_habit", "vitamin", JsonSerializer.SerializeToElement(new { parent_habit_id = parents[0].Id, title = vitamin, frequency_unit = "Week", frequency_quantity = 1 })),
                new("create_habit", "statin", JsonSerializer.SerializeToElement(new { parent_habit_id = parents[1].Id, title = statin, frequency_unit = "Day", frequency_quantity = 1 }))
            ],
                ConversationContext = new()
            }));
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>()).Returns(Result.Success(new AiResponse { TextMessage = "Nothing saved." }));

        var held = await CreateHandler().Handle(new(_userId, message), default);

        var pending = held.Value.PendingOperations.Should().ContainSingle().Which;
        var stored = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        stored.OperationId.Should().Be(AccountChangeSet.OperationName);
        var confirmation = _pendingOperationStore.Confirm(_userId, pending.Id)!;
        var approved = await _executor.ExecuteAsync(new(_userId, stored.OperationId, stored.Arguments,
            stored.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));
        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded);
        await _habitRepo.Received(1).AddAsync(Arg.Is<Habit>(habit => habit.Title == vitamin
            && habit.ParentHabitId == parents[0].Id && habit.FrequencyUnit == FrequencyUnit.Week), Arg.Any<CancellationToken>());
        await _habitRepo.Received(1).AddAsync(Arg.Is<Habit>(habit => habit.Title == statin
            && habit.ParentHabitId == parents[1].Id && habit.FrequencyUnit == FrequencyUnit.Day), Arg.Any<CancellationToken>());
    }

    private PendingOperationRevisionService ParentRevisionService() => new(_pendingOperationStore, _previewer,
        new RevisePendingOperationRequestValidator(), _toolRegistry);

    private Habit[] ParentAccount(string language)
    {
        _user.SetLanguage(language);
        var parents = new[] { "Post Lunch", "Before Bed" }.Select(title => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            _userId, title, FrequencyUnit.Day, 1, Today)).Value).ToArray();
        UseParentHabits(parents);
        _mediator.Send(Arg.Any<Orbit.Application.Chat.Tools.CheckChatCommandQuery>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        return parents;
    }

    private void UseParentHabits(Habit[] habits)
    {
        var existingSteps = habits.Where(parent => parent.ParentHabitId is null
            && habits.All(child => child.ParentHabitId != parent.Id)).Select(parent => Habit.Create(new HabitCreateParams(
                HabitSchedule.Recurring, _userId, "Existing step", FrequencyUnit.Day, 1, Today, ParentHabitId: parent.Id)).Value).ToArray();
        UseHabits([.. habits, .. existingSteps]);
    }

    private void UseHabits(Habit[] habits)
    {
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        _habitRepo.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.FirstOrDefault(call.Arg<Expression<Func<Habit, bool>>>().Compile()));
        _habitRepo.FindTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
    }
}
