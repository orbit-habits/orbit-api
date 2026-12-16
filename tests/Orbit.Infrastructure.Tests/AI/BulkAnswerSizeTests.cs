#pragma warning disable OPENAI001

using System.ClientModel.Primitives;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenAI.Responses;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;
using Orbit.ChangeListProbe;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.AI;
using Orbit.Infrastructure.Services;
using Xunit.Abstractions;

namespace Orbit.Infrastructure.Tests.AI;

/// <summary>One write call with the most records that a call takes has to fit in one answer of the model, on the real declarations.</summary>
public sealed class BulkAnswerSizeTests(ITestOutputHelper output)
{
    private const int Headroom = 2048;

    public static TheoryData<string> Catalogs() => [.. ChangeListCatalogs.Clients];

    [Theory]
    [MemberData(nameof(Catalogs))]
    public async Task AWriteCallWithTheMostRecords_FitsInOneAnswer(string client)
    {
        var catalog = await ChangeListCatalogs.BuildAsync(true, client);
        var sizes = catalog.Parameters()
            .Select(tool => (tool.Name, Call: FullCall(tool.Parameters)))
            .Where(tool => tool.Call is not null)
            .Select(tool => (tool.Name, Tokens: O200kTokenCounter.Shared.CountTokens(tool.Call!.ToJsonString())))
            .OrderByDescending(tool => tool.Tokens).ToArray();
        foreach (var (name, tokens) in sizes) output.WriteLine($"{client} {name}: {tokens}");

        sizes.Select(tool => tool.Name).Should().Contain(["bulk_update_habits", "bulk_create_habits", "bulk_reschedule_habits", "create_goal"]);
        sizes.Should().OnlyContain(tool => tool.Tokens + Headroom <= AiOutputTokenLimits.ForPurpose("chat"));
    }

    [Fact]
    public async Task TheCompactAnswerOfTheModel_ReachesTheTurnAsTheOrdinaryArguments()
    {
        const string Id = "11111111-1111-4111-8111-111111111111";
        var response = ResponsesTestData.Response();
        response.OutputItems.Add(ResponseItem.CreateFunctionCallItem("edit", "bulk_update_habits", BinaryData.FromString($$"""
            {"filter":null,"updates":null,"items":[
              {"habit_id":"{{Id}}","updates":{"set_fields":[{"title":"Round 01"},{"checklist_items":[{"text":"Warm up","is_checked":false}]}]},"set_fields":[{"tag_ids":[]}]},
              {"habit_id":"{{Id}}","updates":{"set_fields":[]},"set_fields":[{"clear_parent":true}]}]}
            """)));
        response.OutputItems.Add(ResponseItem.CreateFunctionCallItem("create", "bulk_create_habits", BinaryData.FromString("""
            {"habits":[{"title":"Read 01","frequency_unit":"Day","frequency_quantity":1},{"title":"Pay rent","frequency_unit":"OneTime"}],
             "same_settings":[{"entry_title":"Read 01","titles":["Read 01","Read 02","Read 03"]}]}
            """)));
        var client = new AiCompletionClient(new ResponsesClient(new System.ClientModel.ApiKeyCredential("test-key"),
            new ResponsesClientOptions { Endpoint = new Uri("https://orbit.test/v1"), Transport = new HttpClientPipelineTransport(new HttpClient(new FixedAnswer(response))) }),
            NullLogger<AiCompletionClient>.Instance, Substitute.For<IAiUsageRecorder>());
        var service = new AiIntentService(AiBudgetTestDouble.Wrap(client), Substitute.For<IAiUsageRecorder>(), NullLogger<AiIntentService>.Instance);

        var result = await service.SendWithToolsAsync(new("Change them", "system", [], Guid.NewGuid()));

        result.IsSuccess.Should().BeTrue(result.Error);
        var calls = result.Value.ToolCalls!;
        JsonNode.DeepEquals(JsonNode.Parse(calls[0].Args.GetRawText()), JsonNode.Parse($$"""
            {"filter":null,"updates":null,"items":[
              {"habit_id":"{{Id}}","updates":{"title":"Round 01","checklist_items":[{"text":"Warm up","is_checked":false}]},"tag_ids":[]},
              {"habit_id":"{{Id}}","updates":{},"clear_parent":true}]}
            """)).Should().BeTrue(calls[0].Args.GetRawText());
        JsonNode.DeepEquals(JsonNode.Parse(calls[1].Args.GetRawText()), JsonNode.Parse("""
            {"habits":[{"title":"Read 01","frequency_unit":"Day","frequency_quantity":1},{"title":"Read 02","frequency_unit":"Day","frequency_quantity":1},
              {"title":"Read 03","frequency_unit":"Day","frequency_quantity":1},{"title":"Pay rent","frequency_unit":"OneTime"}]}
            """)).Should().BeTrue(calls[1].Args.GetRawText());
    }

    private sealed class FixedAnswer(ResponseResult response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(ModelReaderWriter.Write(response).ToString(), System.Text.Encoding.UTF8, "application/json")
            });
    }

    private static JsonObject? FullCall(JsonElement schema)
    {
        var records = schema.GetProperty("properties").EnumerateObject().FirstOrDefault(field =>
            field.Name == "habits" || !field.Name.StartsWith("orbit_", StringComparison.Ordinal)
            && ToolSchemaReferences.Resolve(field.Value, schema).TryGetProperty("maxItems", out var most) && most.GetInt32() == AppConstants.MaxBulkOperationSize);
        if (records.Value.ValueKind != JsonValueKind.Object) return null;
        var call = Value(schema, schema, "", 0)!.AsObject();
        var item = ToolSchemaReferences.Resolve(records.Value, schema).GetProperty("items");
        call[records.Name] = new JsonArray([.. Enumerable.Range(1, AppConstants.MaxBulkOperationSize)
            .Select(number => Value(item, schema, records.Name, number))]);
        return call;
    }

    private static JsonNode? Value(JsonElement schema, JsonElement root, string name, int number)
    {
        schema = ToolSchemaReferences.Resolve(schema, root);
        if (schema.TryGetProperty("anyOf", out var options))
            return options.EnumerateArray().Any(option => option.TryGetProperty("type", out var kind) && kind.ToString() == "null")
                ? null : Value(options.EnumerateArray().First(option => option.GetRawText().Contains("\"title\"", StringComparison.Ordinal)), root, name, number);
        var type = schema.GetProperty("type");
        if (type.ValueKind == JsonValueKind.Array && name is not ("title" or "name")) return null;
        if (schema.TryGetProperty("properties", out var fields))
            return new JsonObject(fields.EnumerateObject().Select(field =>
                KeyValuePair.Create(field.Name, Value(field.Value, root, field.Name, number))));
        if (name == SparseToolObject.Field)
            return schema.GetRawText().Contains("\"title\"", StringComparison.Ordinal) ? new JsonArray(Value(schema.GetProperty("items"), root, "", number)) : [];
        if (schema.TryGetProperty("enum", out var values)) return JsonNode.Parse(values[0].GetRawText());
        return type.ValueKind == JsonValueKind.Array ? $"Round {number}" : type.GetString() switch
        {
            "array" => new JsonArray(),
            "boolean" => false,
            "integer" or "number" => 10,
            _ when name.EndsWith("_id", StringComparison.Ordinal) || name.EndsWith("_ids", StringComparison.Ordinal) => Guid.NewGuid().ToString(),
            _ when name.EndsWith("date", StringComparison.Ordinal) => "2026-01-01",
            _ => $"Round {number}"
        };
    }
}
