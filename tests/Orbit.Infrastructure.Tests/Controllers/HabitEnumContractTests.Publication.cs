using System.Text.Json;
using FluentAssertions;
using Orbit.Api.Controllers;
using Orbit.Api.OpenApi;
using Orbit.Domain.Enums;
using Orbit.Domain.ValueObjects;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class HabitEnumContractTests
{
    [Theory]
    [InlineData("openapi.json")]
    [InlineData("openapi_v2.json")]
    public void LegacyDocuments_ExplicitlyRetainKnownInaccuracies(string file)
    {
        using var document = ReadDocument(file);
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        foreach (var type in new[] { typeof(FrequencyUnit), typeof(DayOfWeek), typeof(InstanceStatus) })
        {
            var schema = schemas.GetProperty(type.Name);
            schema.EnumerateObject().Select(p => p.Name).Should().Equal("type");
            schema.GetProperty("type").GetString().Should().Be("integer");
            foreach (var value in Enum.GetValues(type))
                Allows(schema, JsonSerializer.SerializeToElement(value, type, Mvc), document.RootElement).Should().BeFalse();
        }
        var reminder = schemas.GetProperty("ScheduledReminderWhen");
        reminder.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("enum", "description");
        reminder.GetProperty("enum").EnumerateArray().Select(v => v.GetString()).Should().Equal("same_day", "day_before");
        foreach (var when in Enum.GetValues<ScheduledReminderWhen>())
            Allows(reminder, JsonSerializer.SerializeToElement(when, Mvc), document.RootElement).Should().BeFalse();
    }

    public static TheoryData<string, bool> ReminderForms()
    {
        var cases = new TheoryData<string, bool>();
        foreach (var type in new[] { typeof(ScheduledReminderWhen) })
        {
            foreach (var name in Enum.GetNames(type))
                foreach (var form in new[] { name, name.ToLowerInvariant(), name.ToUpperInvariant(), name + ",", name + ", SameDay" })
                    cases.Add(JsonSerializer.Serialize(form), true);
        }
        foreach (var whitespace in "\t\n\v\f\r \u0085\u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000")
            cases.Add(JsonSerializer.Serialize(whitespace + "SameDay" + whitespace), true);
        foreach (var token in new[] { "0", "1", "99", "-1", "2147483647", "-2147483648", "\"+0002147483647\"", "\"-0002147483648\"", "\"-000\"", "\"same_day\"", "\"day_before\"" })
            cases.Add(token, true);
        foreach (var token in new[] { "\"SAME_DAY\"", "\"DAY_BEFORE\"", "\" same_day \"", "\"same_day,DayBefore\"", "\"unknown\"", "\"SameDay,,DayBefore\"", "\"1,2\"", "\"2147483648\"", "\"-2147483649\"", "2147483648", "-2147483649", "true", "{}", "1.5", "\"\"", "\"0x1\"", "\"1.0\"" })
            cases.Add(token, false);
        return cases;
    }

    [Theory]
    [MemberData(nameof(ReminderForms))]
    public void CorrectedReminderSchemas_MatchActualRequestRecords(string token, bool accepted)
    {
        var json = $$"""{"title":"Demo","scheduledReminders":[{"when":{{token}},"time":"08:00"}],"relativeReminders":[{"when":{{token}},"time":"08:00"},{"minutesBefore":15,"when":null,"time":null}]}""";
        foreach (var type in RequestTypes.Where(t => t.GetProperty("ScheduledReminders") is not null))
        {
            Action bind = () => JsonSerializer.Deserialize(json, type, Mvc);
            if (accepted) bind.Should().NotThrow();
            else bind.Should().Throw<JsonException>();
            foreach (var artifact in OpenApiArtifact.All.Where(a => a.Revision == "r2"))
            {
                using var document = ReadDocument(Path.GetFileName(artifact.Path));
                var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
                var input = schemas.GetProperty("ScheduledReminderWhenInput");
                Allows(input, JsonSerializer.Deserialize<JsonElement>(token), document.RootElement).Should().Be(accepted);
                if (accepted)
                    AssertEnumProperties(JsonSerializer.Deserialize<JsonElement>(json), schemas.GetProperty(type.Name), document.RootElement);
            }
        }
    }

    [Theory]
    [MemberData(nameof(ReminderInputContractTests.OutputContracts), MemberType = typeof(ReminderInputContractTests))]
    public void CorrectedSchemas_CoverActualNestedOutputAndNullReminders(Type type, bool optionalNulls)
    {
        var value = ReminderInputContractTests.OutputValue(type, optionalNulls);
        var actual = JsonSerializer.Serialize(value, type, Mvc);
        actual.Should().Be(JsonSerializer.Serialize(value, type, ReminderInputContractTests.BaselineOptions(Mvc)));
        foreach (var artifact in OpenApiArtifact.All.Where(a => a.Revision == "r2"))
        {
            using var document = ReadDocument(Path.GetFileName(artifact.Path));
            var schemaName = type.IsGenericType ? "PaginatedResponseOfHabitScheduleItem" : type.Name;
            AssertEnumProperties(JsonSerializer.Deserialize<JsonElement>(actual),
                document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty(schemaName), document.RootElement);
        }
    }
}
