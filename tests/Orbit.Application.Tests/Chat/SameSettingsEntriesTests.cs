using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;

namespace Orbit.Application.Tests.Chat;

public class SameSettingsEntriesTests
{
    [Theory]
    [InlineData("bulk_create_habits", "habits")]
    [InlineData("create_goal", "items")]
    public void Expand_WritesOneEntryForEachTitleWithTheSettingsOfItsEntry(string operation, string field)
    {
        var titles = Enumerable.Range(1, 80).Select(number => $"Record {number:00}").ToArray();
        var arguments = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            [field] = new object[] { new { title = titles[0], unit = "times" }, new { title = "Other", unit = "km" } },
            ["same_settings"] = new[] { new { entry_title = titles[0], titles } }
        });

        var expanded = SameSettingsEntries.Expand(operation, arguments);

        expanded.EnumerateObject().Select(property => property.Name).Should().Equal(field);
        var entries = expanded.GetProperty(field).EnumerateArray().ToArray();
        entries.Select(entry => entry.GetProperty("title").GetString()).Should().Equal([.. titles, "Other"]);
        entries.Take(80).Should().OnlyContain(entry => entry.GetProperty("unit").GetString() == "times");
    }

    [Theory]
    [InlineData("""{"habits":[{"title":"Read"}],"same_settings":null}""", """{"habits":[{"title":"Read"}]}""")]
    [InlineData("""{"habits":[{"title":"Read"}]}""", """{"habits":[{"title":"Read"}]}""")]
    [InlineData("""{"habits":[{"title":"Read","habit_id":"1"}],"same_settings":[{"entry_title":"Read","titles":["Run"]}]}""",
        """{"habits":[{"title":"Read","habit_id":"1"},{"title":"Run"}]}""")]
    public void Expand_KeepsACallWithNoCopiesAndNeverCopiesAnIdentity(string arguments, string expected)
    {
        using var call = JsonDocument.Parse(arguments);

        var expanded = SameSettingsEntries.Expand("bulk_create_habits", call.RootElement);

        JsonNode.DeepEquals(JsonNode.Parse(expanded.GetRawText()), JsonNode.Parse(expected)).Should().BeTrue(expanded.GetRawText());
    }

    [Theory]
    [InlineData("bulk_create_habits", """{"habits":[{"title":"Read 01"},{"title":"Pay rent"}],"same_settings":[{"entry_title":"Read","titles":["Read 01","Read 02"]}]}""")]
    [InlineData("bulk_create_habits", """{"habits":null,"same_settings":[{"entry_title":"Read 01","titles":["Read 01","Read 02"]}]}""")]
    [InlineData("create_goal", """{"title":"Read 01","items":null,"same_settings":[{"entry_title":"Read 01","titles":["Read 01","Read 02"]}]}""")]
    [InlineData("create_goal", """{"items":[{"title":"Read 01"}],"same_settings":[{"entry_title":"Run","titles":["Run 02"]}]}""")]
    public async Task AGroupWithNoEntryOfItsOwn_IsRefusedWholeAndNeverGuessed(string operation, string arguments)
    {
        using var call = JsonDocument.Parse(arguments);
        var expanded = SameSettingsEntries.Expand(operation, call.RootElement);
        IAiTool tool = operation == "create_goal" ? new CreateGoalTool(null!) : new BulkCreateHabitsTool(null!);

        var result = await tool.ExecuteAsync(expanded, Guid.NewGuid(), CancellationToken.None);

        JsonNode.DeepEquals(JsonNode.Parse(expanded.GetRawText()), JsonNode.Parse(arguments)).Should().BeTrue(expanded.GetRawText());
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("same_settings needs its complete entry");
    }
}
