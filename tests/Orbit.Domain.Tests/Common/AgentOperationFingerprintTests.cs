using FluentAssertions;
using Orbit.Domain.Common;

namespace Orbit.Domain.Tests.Common;

public class AgentOperationFingerprintTests
{
    [Fact]
    public void Compute_ReturnsFixedLengthHexRegardlessOfPayloadSize()
    {
        var largeArguments = $$"""{"habits":[{{string.Join(",", Enumerable.Range(1, 50).Select(index => $$"""{"title":"Habit {{index}} with a deliberately long descriptive title"}"""))}}]}""";

        var fingerprint = AgentOperationFingerprint.Compute("bulk_create_habits", largeArguments);

        fingerprint.Should().HaveLength(64);
        fingerprint.Should().MatchRegex("^[0-9A-F]{64}$");
    }

    [Fact]
    public void Compute_IsDeterministicForIdenticalInput()
    {
        AgentOperationFingerprint.Compute("create_habit", """{"title":"Read"}""")
            .Should().Be("AECEBB20" + "F2903C74" + "C2E5CA61" + "E3AC674B" + "39C05E95" + "BA8E8C1B" + "F03D976F" + "078D12AB");
    }

    [Fact]
    public void Compute_DiffersAcrossOperationsAndArguments()
    {
        var baseline = AgentOperationFingerprint.Compute("create_habit", """{"title":"Read"}""");

        AgentOperationFingerprint.Compute("delete_habit", """{"title":"Read"}""")
            .Should().NotBe(baseline);
        AgentOperationFingerprint.Compute("create_habit", """{"title":"Run"}""")
            .Should().NotBe(baseline);
    }

    [Fact]
    public void Compute_IsStableAcrossKeyOrderAndWhitespace()
    {
        const string sha256OfCanonicalForm = "6FDF91F6" + "E92E18E2" + "BBA0C338" + "C38AB10A" + "9C5EC323" + "BE543CE9" + "64BF6850" + "D352DBD0";

        var original = AgentOperationFingerprint.Compute(
            "bulk_create_habits",
            """{"habits":[{"title":"Read","isBadHabit":false}],"note":"x"}""");

        var jsonbRoundTrip = AgentOperationFingerprint.Compute(
            "bulk_create_habits",
            """
            { "note": "x", "habits": [ { "isBadHabit": false, "title": "Read" } ] }
            """);

        original.Should().Be(sha256OfCanonicalForm);
        jsonbRoundTrip.Should().Be(sha256OfCanonicalForm);
    }

    [Fact]
    public void Compute_TreatsNonJsonArgumentsAsOpaque()
    {
        var fingerprint = AgentOperationFingerprint.Compute("op", "not json at all");

        fingerprint.Should().Be("36DE5C35" + "592D1EF9" + "06ADFB87" + "8250ED94" + "A4BE71AE" + "927D5A8C" + "82164A0E" + "C3D0FA05");
    }
}
