using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    [Theory]
    [InlineData("create_habit", "pt-BR", "Crie a tarefa 'Read 2026-10-27'.", "Read 2026-10-27")]
    [InlineData("create_habit", "en", "Create a task named 'Ler 2026-10-27'.", "Ler 2026-10-27")]
    [InlineData("update_habit", "pt-BR", "Renomeie Post Lunch para 'Read 2026-10-27'.", "Read 2026-10-27")]
    [InlineData("update_habit", "en", "Rename Post Lunch to 'Ler 2026-10-27'.", "Ler 2026-10-27")]
    public async Task HabitTitles_NamedTitleSurvivesPreviewNormalization(string operation, string locale, string message, string title)
    {
        var parents = ParentAccount(locale);
        var arguments = operation == "create_habit"
            ? JsonSerializer.Serialize(new { title, frequency_unit = "OneTime" })
            : JsonSerializer.Serialize(new { habit_id = parents[0].Id, title });
        ScriptToolCall(arguments, operation);

        var result = await CreateHandler().Handle(new(_userId, message, ClientContext: new AgentClientContext(Locale: locale)), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Which;
        var stored = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        var item = stored.Arguments.TryGetProperty("habits", out var habits) ? habits[0] : stored.Arguments;
        item.GetProperty("title").GetString().Should().Be(title);
        if (operation == "create_habit")
            pending.Items.Should().ContainSingle().Which.EntityName.Should().Be(title);
        else
            pending.Items.Should().ContainSingle().Which.Fields.Should().ContainSingle(field => field.Field == "title")
                .Which.NewValue.Should().Be(title);
    }
}
