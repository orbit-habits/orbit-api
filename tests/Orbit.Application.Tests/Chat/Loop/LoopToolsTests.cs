using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Loop;
using Orbit.Application.Chat.Tools;

namespace Orbit.Application.Tests.Chat.Loop;

public class LoopToolsTests
{
    private const int MostDepth = 4;

    private static readonly AiToolRegistry Registry = new(typeof(IAiTool).Assembly.GetTypes()
        .Where(type => type.IsClass && !type.IsAbstract && typeof(IAiTool).IsAssignableFrom(type))
        .Select(type => (IAiTool)RuntimeHelpers.GetUninitializedObject(type)));

    public static TheoryData<string> ServerTools => [.. LoopTools.Names.Where(name => name != LoopTools.Withdraw)];

    private static JsonElement Declared(string name) => LoopTools.Declarations.Select(tool => JsonSerializer.SerializeToElement(tool))
        .Single(tool => tool.GetProperty("name").GetString() == name).GetProperty("parameters");

    [Theory]
    [MemberData(nameof(ServerTools))]
    public void EachTool_ExistsInTheAppAndReadsEachFieldThatTheModelSees(string name)
    {
        var tool = Registry.GetTool(name);

        tool.Should().NotBeNull().And.NotBeAssignableTo<IMcpOnlyAiTool>();
        Compare(Declared(name), Declared(name), JsonSerializer.SerializeToElement(tool!.GetParameterSchema()), name, 0);
    }

    [Fact]
    public void TheList_NamesEachToolOneTimeAndLeavesOutTheToolsForOneHabit()
    {
        LoopTools.Names.Should().HaveCount(LoopTools.Declarations.Count).And.Contain(LoopTools.Withdraw)
            .And.NotContain(["create_habit", "log_habit", "skip_habit", "delete_habit", "ask", "revise_pending_changes", "manage_feature_flags"]);
    }

    [Fact]
    public void TheText_HasNoDashThatTheAppNeverWrites() =>
        (LoopInstructions.Text + JsonSerializer.Serialize(LoopTools.Declarations)).Should().NotContainAny("\u2014", "\u2013", "\\u2014", "\\u2013");

    [Fact]
    public void ReusedItemDeclaration_AllowsClearerTitleAndChangedFields()
    {
        var description = Declared("bulk_create_habits")
            .GetProperty("$defs")
            .GetProperty("item")
            .GetProperty("properties")
            .GetProperty("habit_id")
            .GetProperty("description")
            .GetString();

        description.Should().NotContain("Send its present title")
            .And.Contain("clearer title");
    }

    /// <summary>Each field and each allowed value that the model sees is one that the tool reads.</summary>
    private static void Compare(JsonElement root, JsonElement seen, JsonElement read, string path, int depth)
    {
        if (depth > MostDepth) return;
        seen = Resolve(root, seen);
        if (seen.TryGetProperty("enum", out var values) && Enum(read) is { } allowed)
            values.EnumerateArray().Select(value => value.GetString()).Should().BeSubsetOf(allowed, path);
        if (seen.TryGetProperty("items", out var item) && Find(read, "items") is { } readItem) Compare(root, item, readItem, path + "[]", depth + 1);
        if (!seen.TryGetProperty("properties", out var fields)) return;
        var known = Find(read, "properties");
        known.Should().NotBeNull(path);
        foreach (var field in fields.EnumerateObject())
        {
            known!.Value.TryGetProperty(field.Name, out var schema).Should().BeTrue($"{path}.{field.Name} is a field of the tool");
            Compare(root, field.Value, schema, $"{path}.{field.Name}", depth + 1);
        }
    }

    private static JsonElement Resolve(JsonElement root, JsonElement value) => value.TryGetProperty("$ref", out var reference)
        ? root.GetProperty("$defs").GetProperty(reference.GetString()!.Split('/')[^1]) : value;

    private static JsonElement? Find(JsonElement schema, string name) => schema.TryGetProperty(name, out var found) ? found : null;

    private static string?[]? Enum(JsonElement schema) => Find(schema, "enum") is { } values
        ? [.. values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString())] : null;
}
