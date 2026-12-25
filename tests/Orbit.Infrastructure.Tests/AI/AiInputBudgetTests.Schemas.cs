#pragma warning disable OPENAI001

using System.IO.Compression;
using System.Text.Json;
using Orbit.Application.Chat.Tools;
using System.Text.Json.Nodes;
using FluentAssertions;
using MediatR;
using NSubstitute;
using OpenAI.Responses;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Models;
using System.ClientModel.Primitives;

namespace Orbit.Infrastructure.Tests.AI;

public partial class AiInputBudgetTests
{
    [Fact]
    public async Task RecursiveToolCall_OverServerDepthReturnsValidationFeedbackToModel()
    {
        var mediator = Substitute.For<IMediator>();
        var tool = new BulkCreateHabitsTool(mediator);
        var item = new JsonObject { ["title"] = "Activity" };
        for (var level = 1; level < 6; level++)
            item = new() { ["title"] = "Routine", ["sub_habits"] = new JsonArray(item) };
        var arguments = JsonSerializer.SerializeToElement(new { habits = new[] { item } });
        var response = ResponsesTestData.Response();
        response.OutputItems.Add(ResponseItem.CreateFunctionCallItem("too-deep", tool.Name, BinaryData.FromString(arguments.GetRawText())));
        var transport = new SequenceHandler(ModelReaderWriter.Write(response).ToString(), ResponsesTestData.Text("Please revise the hierarchy."));
        var service = BuildService(transport);
        var first = await service.SendWithToolsAsync(new("Organize my activities.", "Use the declared tools.",
            [new { name = tool.Name, description = tool.Description, parameters = tool.GetParameterSchema() }]));
        first.IsSuccess.Should().BeTrue();
        var call = first.Value.ToolCalls.Should().ContainSingle().Subject;
        var validation = await tool.CheckArgumentsAsync(call.Args, Guid.NewGuid(), default);
        validation.Error.Should().StartWith("Invalid tool arguments.");

        var continued = await service.ContinueAsync(first.Value.ConversationContext!, [new(call.Id, JsonSerializer.Serialize(new { error = validation.Error }))]);

        continued.IsSuccess.Should().BeTrue();
        transport.Bodies.Should().HaveCount(2);
        using var request = JsonDocument.Parse(transport.Bodies[1]);
        var result = request.RootElement.GetProperty("input").EnumerateArray()
            .Single(item => item.GetProperty("type").GetString() == "function_call_output");
        using var feedback = JsonDocument.Parse(result.GetProperty("output").GetString()!);
        feedback.RootElement.GetProperty("error").GetString().Should().Be(validation.Error);
        mediator.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void HabitSchema_UsesRecursiveDefinition()
    {
        var schema = RegisteredTools().Single(tool => tool.Name == "create_habit").GetParameterSchema();
        var compact = ToolSchemaReferences.Compact(schema);
        compact["$defs"]!.AsObject().ContainsKey("habit").Should().BeTrue(compact.ToJsonString());
    }

    [Fact]
    public async Task Schemas_ExpandToTheReviewedInlinedContractWithinServerDepth()
    {
        using var stream = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory,
            "Fixtures/ToolSchemas/inlined.json.gz")), CompressionMode.Decompress);
        var baseline = (await JsonSerializer.DeserializeAsync<Dictionary<string, JsonElement>>(stream))!;
        var schemas = RegisteredTools().ToDictionary(tool => "source/" + tool.Name, tool => JsonSerializer.SerializeToElement(tool.GetParameterSchema()));
        schemas.Keys.Should().BeEquivalentTo(baseline.Keys);
        foreach (var (name, original) in baseline)
        {
            var current = JsonSerializer.SerializeToElement(ToolSchemaReferences.Compact(schemas[name]));
            var maximum = name.EndsWith("/create_sub_habit", StringComparison.Ordinal) ? 4 : 5;
            var expanded = ToolSchemaExpansion.Expand(current, maximum);
            JsonElement.DeepEquals(expanded, original).Should().BeTrue(name + " constraints and descriptions must survive reference expansion");
        }
    }

}
