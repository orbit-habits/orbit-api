using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    [Theory]
    [InlineData("a reused habit in the list", false)]
    [InlineData("a second creation call in the round", false)]
    [InlineData("one entry in the list", false)]
    [InlineData("a reused habit in the list", true)]
    [InlineData("a second creation call in the round", true)]
    [InlineData("one entry in the list", true)]
    public async Task SameSettings_WithNoEntryOfItsOwn_IsRefusedBeforeACallIsRebuilt(string rewrite, bool changePlan)
    {
        ParentAccount("en");
        if (changePlan)
            EnableChangePlanFlag();
        ScriptToolCall("{}", "bulk_create_habits");
        string[] listed = rewrite switch
        {
            "one entry in the list" => ["Read 01"],
            "a reused habit in the list" => ["Read 01", "Post Lunch"],
            _ => ["Read 01", "Walk"]
        };
        var shortForm = new AiToolCall("bulk_create_habits", "short", JsonSerializer.SerializeToElement(new
        {
            habits = listed.Select(title => new { title, frequency_unit = "Day", frequency_quantity = 1 }),
            same_settings = new[] { new { entry_title = "Read", titles = new[] { "Read 01", "Read 02", "Read 03" } } }
        }));
        var second = new AiToolCall("create_habit", "second",
            JsonSerializer.SerializeToElement(new { title = "Stretch", frequency_unit = "Day", frequency_quantity = 1 }));
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = rewrite.StartsWith("a second", StringComparison.Ordinal) ? [shortForm, second] : [shortForm], ConversationContext = new() }));
        var answers = new List<AiToolCallResult>();
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolCallResult>>(),
            Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                answers.AddRange(call.Arg<IReadOnlyList<AiToolCallResult>>());
                return Result.Success(new AiResponse { TextMessage = "Which settings do they share?", ConversationContext = new() });
            });

        var result = await CreateHandler().Handle(new(_userId, "Create three daily habits: Read 01, Read 02 and Read 03"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        JsonSerializer.Serialize(answers.First(answer => answer.Id == "short")).Should().Contain("same_settings needs its complete entry");
        JsonSerializer.Serialize(result.Value.PendingOperations).Should().NotContain("Read 01");
    }
}
