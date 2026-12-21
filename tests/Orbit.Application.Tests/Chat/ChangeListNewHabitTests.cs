using FluentAssertions;
using Orbit.Application.Chat.Tools.Implementations;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A list that creates a habit and declares a log for it (thomasluizon/orbit-tickets#2225). "marca ai" asks to write the habit down, and a
/// habit that waits for its confirmation has no record to log.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData("pt-BR", "vou na academia de 2a 4a e 6a.. marca ai", "log", true)]
    [InlineData("en", "gym on mon, wed and fri.. mark it", "log", true)]
    [InlineData("en", "gym on mon, wed and fri.. mark it", "skip", true)]
    [InlineData("en", "gym on mon, wed and fri, and mark my Water done", "log", false)]
    [InlineData("en", "gym on mon, wed and fri, and mark all my habits done", "log", false)]
    [InlineData("en", "gym on mon, wed and fri, and delete the last one", "delete", false)]
    public async Task NewHabit_ALogOfAHabitThatTheListCreatesIsNotMissing(string language, string message, string beside, bool held)
    {
        var create = new BulkCreateHabitsTool(_mediator);
        var single = new CreateHabitTool(_userDateService, _mediator);

        var run = await RunChangeListAsync(language,
            _ => ChangeList(null, true, ("create", create.Name, new
            {
                request_actions = new[] { "create", beside },
                habits = new[] { new { title = "Academia", frequency_unit = "Day", frequency_quantity = 1, days = new[] { "Monday", "Wednesday", "Friday" } } }
            })),
            _ => [Text(language)],
            arrange: (store, _) => HoldWritesIn(store, create, single),
            message: message, tools: [create, single]);

        var errors = run.ToolResults.SelectMany(round => round).Where(result => !result.Success).SelectMany(ErrorsOf).Select(error => error.Code);
        if (held)
        {
            errors.Should().BeEmpty();
            run.Result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().ContainSingle();
        }
        else
            errors.Should().Equal("action_missing");
    }
}
