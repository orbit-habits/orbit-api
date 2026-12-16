using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Validators;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat;

public sealed partial class PendingOperationChangePreviewerTests
{
    [Theory]
    [InlineData("bulk_update_habits", "items", """{"title":"Renamed"}""")]
    [InlineData("bulk_update_habits", "revised_items", """{"title":"Renamed"}""")]
    [InlineData("bulk_reschedule_habits", "items", """{"due_date":"2026-09-26"}""")]
    [InlineData("bulk_reschedule_habits", "revised_items", """{"due_date":"2026-09-26"}""")]
    public async Task PreviewAsync_PerHabitCallInTheSchemaPropertyName_HoldsOneItemForEachHabit(
        string operationId, string property, string updates)
    {
        var habits = new[] { CreateHabit("One", null), CreateHabit("Two", null) };
        Setup(habits);
        var items = string.Join(",", habits.Select(habit => $$"""{"habit_id":"{{habit.Id}}","updates":{{updates}}}"""));

        var preview = await Preview(operationId, $$"""{"{{property}}":[{{items}}]}""");

        preview.Should().NotBeNull();
        preview!.Items.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("items", true)]
    [InlineData("revised_items", true)]
    [InlineData("filter", false)]
    public void RestartPlanValidator_ReadsBothNamesOfThePerHabitArray(string property, bool read)
    {
        var today = new DateOnly(2026, 9, 25);
        var habits = new[] { CreateHabit("One", null), CreateHabit("Two", null) };
        var items = string.Join(",", habits.Select((habit, index) =>
            $$$"""{"habit_id":"{{{habit.Id}}}","updates":{"due_date":"{{{today.AddDays(index):yyyy-MM-dd}}}"}}"""));
        var arguments = JsonDocument.Parse($$"""{"restart_plan":true,"{{property}}":[{{items}}]}""").RootElement.Clone();

        var result = new RestartPlanValidator().Validate(new RestartPlanProposal(arguments, today, habits, habits, []));

        result.Errors.Select(error => error.ErrorMessage).Contains(RestartPlanValidator.InvalidItems).Should().Be(!read);
    }
}
