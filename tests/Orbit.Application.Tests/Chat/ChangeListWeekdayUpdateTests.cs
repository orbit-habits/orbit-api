using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The <c>update_habit</c> call that staging refused for a weekday change (thomasluizon/orbit-tickets#2897), with each
/// phrasing of the <c>human-update-days</c> eval case, on the real chat handler, executor and pending store.
/// </summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    /// <summary>Nested, so a test filter on the name of this file finds these tests and they keep the chat handler setup.</summary>
    public sealed class ChangeListWeekdayUpdateTests : IDisposable
    {
        private readonly ChatWriteHoldHandlerTests _host = new();

        public void Dispose() => _host.Dispose();

        private const string RecordedWeekdayCall = """
            {"orbit_write_complete":true,"orbit_dismissed_offer_keys":[],"suggested_fields":null,"clear_fields":null,"habit_id":"HABIT","start_date":null,"parent_habit_id":null,"clear_parent":null,"tag_ids":null,"goal_ids":null,"title":null,"description":null,"emoji":null,"frequency_unit":"Day","frequency_quantity":1,"interval_weeks":null,"month_days":null,"days":["Tuesday","Thursday"],"due_date":null,"end_date":null,"due_time":null,"due_end_time":null,"is_general":null,"slip_alert_enabled":null,"relative_reminders":null,"repeat_reminder":null,"is_bad_habit":null,"is_flexible":null,"reminder_enabled":null,"reminder_times":null,"checklist_items":null,"scheduled_reminders":null}
            """;

        [Theory]
        [InlineData("walk only on tuesdays and thursdays", FrequencyUnit.Day)]
        [InlineData("change my walk to tue and thu", FrequencyUnit.Day)]
        [InlineData("the walk.. just tuesday and thursday now", FrequencyUnit.Day)]
        [InlineData("i can only walk Tuesdays and Thursdays, update it", FrequencyUnit.Day)]
        [InlineData("walk: tu/th only", FrequencyUnit.Day)]
        [InlineData("caminhada só terça e quinta", FrequencyUnit.Day)]
        [InlineData("muda a caminhada pra ter e qui", FrequencyUnit.Day)]
        [InlineData("a caminhada .. agora só terça e quinta", FrequencyUnit.Day)]
        [InlineData("só consigo caminhar de 3a e 5a, ajusta ai", FrequencyUnit.Day)]
        [InlineData("caminhada apenas às terças e quintas", FrequencyUnit.Day)]
        [InlineData("deixa a caminhada so na terça e na quinta", FrequencyUnit.Day)]
        [InlineData("caminhada só na 3ª e 5ª", FrequencyUnit.Day)]
        [InlineData("walk only on tuesdays and thursdays", FrequencyUnit.Week)]
        [InlineData("walk only on tuesdays and thursdays", FrequencyUnit.Month)]
        [InlineData("walk only on tuesdays and thursdays", null)]
        [InlineData("walk only on tuesdays and thursdays", FrequencyUnit.Week, true)]
        [InlineData("change my walk to tue and thu", FrequencyUnit.Day, false, false)]
        [InlineData("walk only on tuesdays and thursdays", FrequencyUnit.Week, true, false)]
        public async Task Handle_RecordedWeekdayUpdate_HoldsExactlyThoseWeekdays(
            string message, FrequencyUnit? earlier, bool flexible = false, bool? sentFlexible = null)
        {
            using var pipeline = new ChatToolPipeline();
            var schedule = flexible ? HabitSchedule.Flexible : earlier is null ? HabitSchedule.OneTime : HabitSchedule.Recurring;
            var habit = Habit.Create(new HabitCreateParams(schedule, _host._userId, "Walk", earlier,
                flexible ? 3 : earlier is null ? null : 1, Today)).Value;
            var call = JsonNode.Parse(RecordedWeekdayCall)!.AsObject();
            call["is_flexible"] = sentFlexible;
            var (run, result) = await _host.SendRecordedUpdate(pipeline, habit, message, call.ToJsonString());

            var pending = result.Value.PendingOperations.Should().ContainSingle("the change is previewed").Subject;
            pending.Items.Should().ContainSingle().Which.Fields.Should().ContainSingle(field => field.Field == "days")
                .Which.ProposedValue!.Value.EnumerateArray().Select(day => day.GetString()).Should().Equal("Tuesday", "Thursday");
            var flexibleRows = pending.Items!.Single().Fields.Where(field => field.Field == "is_flexible")
                .Select(field => (field.OldValue, field.NewValue));
            (string?, string?)[] expectedRows = sentFlexible is null ? [] : [(flexible ? "true" : "false", "false")];
            flexibleRows.Should().Equal(expectedRows);
            var execution = _host._pendingOperationStore.GetExecution(_host._userId, pending.Id)!;
            var confirmation = _host._pendingOperationStore.Confirm(_host._userId, pending.Id)!;
            var approved = await run.Executor.ExecuteAsync(new AgentExecuteOperationRequest(_host._userId, execution.OperationId,
                execution.Arguments, execution.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));
            approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, approved.Operation.PolicyReason);
            habit.Days.Should().Equal(DayOfWeek.Tuesday, DayOfWeek.Thursday);
            habit.FrequencyUnit.Should().Be(FrequencyUnit.Day);
            habit.FrequencyQuantity.Should().Be(1);
            habit.Schedule.Should().Be(HabitSchedule.Recurring);
        }

        [Theory]
        [InlineData("is_flexible", false)]
        [InlineData("is_flexible", true)]
        [InlineData("reminder_enabled", false)]
        [InlineData("reminder_enabled", true)]
        [InlineData("is_bad_habit", false)]
        [InlineData("is_bad_habit", true)]
        [InlineData("is_general", false)]
        [InlineData("is_general", true)]
        public async Task Handle_UpdateThatRepeatsAStoredFlag_PreviewsNoChangeOfIt(string flag, bool stored)
        {
            using var pipeline = new ChatToolPipeline();
            var schedule = (flag, stored) switch
            {
                ("is_flexible", true) => HabitSchedule.Flexible,
                ("is_general", true) => HabitSchedule.General,
                _ => HabitSchedule.Recurring
            };
            var habit = Habit.Create(new HabitCreateParams(schedule, _host._userId, "Walk",
                schedule == HabitSchedule.General ? null : FrequencyUnit.Day,
                schedule == HabitSchedule.General ? null : 1,
                Today,
                IsBadHabit: flag == "is_bad_habit" && stored,
                ReminderEnabled: flag == "reminder_enabled" && stored)).Value;
            var call = JsonNode.Parse(RecordedWeekdayCall)!.AsObject();
            foreach (var field in new[] { "days", "frequency_unit", "frequency_quantity" })
                call[field] = null;
            call["description"] = "Around the park";
            call[flag] = stored;

            var (_, result) = await _host.SendRecordedUpdate(pipeline, habit, "describe my walk as around the park", call.ToJsonString());

            var row = result.Value.PendingOperations.Should().ContainSingle("the change is previewed").Subject
                .Items.Should().ContainSingle().Which.Fields.Should().ContainSingle(field => field.Field == flag).Subject;
            row.OldValue.Should().Be(stored ? "true" : "false");
            row.NewValue.Should().Be(row.OldValue);
        }
    }

    private async Task<(OneCallRun Run, Result<ChatResponse> Result)> SendRecordedUpdate(
        ChatToolPipeline pipeline, Habit habit, string message, string call)
    {
        var run = BuildOneCallRun(new CommandLog(), pipeline);
        pipeline.Habits.Add(habit);
        _featureFlagService.GetEnabledKeysForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns([FeatureFlagKeys.AiChangePlan, FeatureFlagKeys.AiBlockFirst]);
        var recorded = JsonDocument.Parse(call.Replace("HABIT", habit.Id.ToString())).RootElement;
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse
            {
                ToolCalls = [new AiToolCall("update_habit", "call_1", recorded)],
                ConversationContext = new()
            }));
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolCallResult>>(),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Review." }));

        return (run, await run.Handler.Handle(new ProcessUserChatCommand(_userId, message,
            ClientContext: new AgentClientContext(SupportsParts: true, SupportsPendingOperationChanges: true)), CancellationToken.None));
    }
}
