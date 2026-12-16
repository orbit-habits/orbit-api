using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Orbit.Application.Chat;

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
    [InlineData("""{"habits":[{"title":"Read","habit_id":"1"}],"same_settings":[{"entry_title":"Unknown","titles":["Run"]}]}""",
        """{"habits":[{"title":"Read","habit_id":"1"},{"title":"Run"}]}""")]
    public void Expand_KeepsACallWithNoCopiesAndNeverCopiesAnIdentity(string arguments, string expected)
    {
        using var call = JsonDocument.Parse(arguments);

        var expanded = SameSettingsEntries.Expand("bulk_create_habits", call.RootElement);

        JsonNode.DeepEquals(JsonNode.Parse(expanded.GetRawText()), JsonNode.Parse(expected)).Should().BeTrue(expanded.GetRawText());
    }
}
