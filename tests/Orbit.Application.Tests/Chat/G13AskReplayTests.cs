using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.FeatureExplanations;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    private static IEnumerable<string?> DeclaredAskReasons(AiToolRequest request) => request.ToolDeclarations
        .Select(value => JsonSerializer.SerializeToElement(value)).Where(value => value.GetProperty("name").GetString() == "ask")
        .SelectMany(value => value.GetProperty("parameters").GetProperty("properties").GetProperty("input").GetProperty("anyOf")
        .EnumerateArray()).SelectMany(form => form.GetProperty("properties").GetProperty("missing_input")
            .GetProperty("enum").EnumerateArray().Select(value => value.GetString()));

    [Theory]
    [InlineData("en", "preference", false)]
    [InlineData("pt-BR", "preference", false)]
    [InlineData("en", "check_in", false)]
    [InlineData("pt-BR", "check_in", false)]
    [InlineData("en", "check_in", true)]
    [InlineData("pt-BR", "check_in", true)]
    public async Task G13_PersonOnlyQuestionsUnlockAfterSuccessfulTypedAccountRead(string language, string reason, bool empty)
    {
        SetupExistingParents(language);
        EnableComposition();
        var handler = CreateRecordAskHandler();
        if (empty) SetupSelectionHabits();
        SetupAiResponse(ToolResponse("query_habits", "context", """{"for_selection":false,"orbit_read_complete":false}"""));
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
            Arg.Any<IReadOnlyList<AiToolCallResult>>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var updates = call.Arg<AiConversationContext>().ToolDeclarationUpdates;
                DeclaredAskReasons(new AiToolRequest("", "", updates)).Distinct().Should()
                    .BeEquivalentTo("habit_setup", "preference", "check_in", "record_selection", "bulk_selection");
                return Result.Success(new AiResponse
                {
                    ConversationContext = TestConversationContext,
                    ToolCalls = [AskWithMissingInput(ToolResponse("ask", "question", ChoiceArguments).ToolCalls!.Single(), reason)]
                });
            });
        var client = new AgentClientContext(SupportsParts: true, PartKinds: ["habitList", "choice"],
            SupportsHabitListCard: true, Locale: language);

        var result = await handler.Handle(new(UserId, "Continue.", ClientContext: client), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.Parts.Should().ContainSingle().Which.Should().BeOfType<ChatBlockPart>().Which.Block.Should().BeOfType<AiChoiceBlock>();
        await AssertOnlyAskSelectionRead();
        await _aiIntentService.Received(1).ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
            Arg.Any<IReadOnlyList<AiToolCallResult>>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());
        AssertStoredComposition(result.Value, client, language);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task G13_FeatureHelpAndFailedReadsDoNotUnlockAccountQuestions(bool featureHelp)
    {
        SetupUserAndPayGate();
        EnableComposition();
        var read = featureHelp ? new DescribeFeatureTool(new FeatureExplanationService(), new AppSurfaceCatalog())
            : ReadTool("query_habits", new Orbit.Application.Chat.Tools.ToolResult(false, Error: "Read unavailable."));
        var handler = CreateHandler(read, RealAskTool());
        UseProductionReadExecutor(read);
        var conversation = new AiConversationContext { Messages = new List<object>(), Options = new object() };
        SetupAiResponse(new AiResponse
        {
            ConversationContext = conversation,
            ToolCalls =
            [
                new(read.Name, "read", ParseArguments(featureHelp ? """{"feature_key":"frequencies"}""" : "{}")),
                AskWithMissingInput(ToolResponse("ask", "question", ChoiceArguments).ToolCalls!.Single(), "check_in")
            ]
        });
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
            Arg.Any<IReadOnlyList<AiToolCallResult>>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Open Today." }));

        var result = await handler.Handle(new(UserId, "Continue.",
            ClientContext: new(SupportsParts: true, PartKinds: ["choice"])), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.Parts!.OfType<ChatBlockPart>().Should().NotContain(part => part.Kind == "choice");
        conversation.ToolDeclarationUpdates.Should().BeEmpty();
        await _blockStore.DidNotReceiveWithAnyArgs().AddAsync(default!, default);
    }

    [Fact]
    public void G13_AskReadGuidanceLimitsTheInitialExceptionToNewHabitDrafts()
    {
        const string guidance = "Before a successful typed account read in this turn, ask is unavailable unless a create tool returned a typed missing-field result for a new habit draft. Submit the requested draft to its create tool first, preserving unspecified fields as null; do not invent missing values to avoid that result. Then ask only for the returned missing_field of its draft_call_id. Never create a draft for advice, a reminder, an existing record, a preference or a check-in. Read account records to resolve those requests; when the read answers the request, return it with orbit_read_complete=true and do not ask.";
        var tool = RealAskTool();
        tool.Description.Should().Contain(guidance);
        var forms = JsonSerializer.SerializeToElement(tool.GetParameterSchema(false,
            [new("draft", "Walk", "frequency_unit", Guid.NewGuid())])).GetProperty("properties")
            .GetProperty("input").GetProperty("anyOf");
        foreach (var form in forms.EnumerateArray())
            form.GetProperty("properties").GetProperty("missing_input").GetProperty("description").GetString().Should().Be(guidance);
    }
}
