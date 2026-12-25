using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Infrastructure.Services;
using PostHog;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>
/// Pins the PostHog wire shape: the Orbit user id is the distinct id, <c>plan</c> travels under
/// <c>$set</c>, and the retired yearly entitlement property travels under <c>$unset</c>.
/// </summary>
public class PostHogProductAnalyticsTests
{
    [Fact]
    public void CaptureUserEvent_UnknownBackgroundPlan_PreservesExistingPersonPlanAndDollarProperties()
    {
        _analytics.CaptureUserEvent(Guid.NewGuid(), "$ai_generation", null,
            new Dictionary<string, object> { ["$ai_input_tokens"] = 100L, ["$ai_is_error"] = false });

        var properties = (Dictionary<string, object>)_postHogClient.ReceivedCalls().Single().GetArguments()[2]!;
        properties.Should().NotContainKey("$set");
        properties["$ai_input_tokens"].Should().Be(100L);
        properties["$ai_is_error"].Should().Be(false);
    }

    [Fact]
    public void CaptureAggregateEvent_BackgroundGeneration_UsesAiAggregateIdentityOnce()
    {
        _analytics.CaptureAggregateEvent("$ai_generation", new Dictionary<string, object> { ["purpose"] = "daily_summary" });

        _postHogClient.ReceivedCalls().Single().GetArguments()[0].Should().Be("aggregate:ai");
    }

    [Theory]
    [InlineData("ai_message_sent", "astra_message_sent")]
    [InlineData("ai_follow_up_sent", "astra_follow_up_sent")]
    [InlineData("ai_block_issued", "astra_block_issued")]
    [InlineData("ai_block_answered", "astra_block_answered")]
    [InlineData("ai_answer_composed", "astra_answer_composed")]
    [InlineData("ai_composition_follow_ups", "astra_composition_follow_ups")]
    [InlineData("ai_proactive_item_created", "astra_proactive_item_created")]
    [InlineData("ai_proactive_item_ended", "astra_proactive_item_ended")]
    public void CaptureUserEvent_RenamedEvent_SendsTheNewAndThePreviousNameWithTheSameProperties(string eventName, string previous)
    {
        var userId = Guid.NewGuid();

        _analytics.CaptureUserEvent(userId, eventName, "Pro", new Dictionary<string, object> { ["form"] = "choice" });

        var calls = _postHogClient.ReceivedCalls().Select(call => call.GetArguments()).ToList();
        calls.Select(arguments => arguments[1]).Should().Equal(eventName, previous);
        calls.Should().OnlyContain(arguments => (string)arguments[0]! == userId.ToString());
        calls.Select(arguments => (Dictionary<string, object>)arguments[2]!).Should().OnlyContain(properties =>
            (string)properties["form"] == "choice" && properties.ContainsKey("$set"));
    }

    [Fact]
    public void CaptureUserEvent_EventWithoutPreviousName_SendsOneEvent()
    {
        _analytics.CaptureUserEvent(Guid.NewGuid(), "habit_ranking_viewed", "Pro");

        _postHogClient.ReceivedCalls().Should().ContainSingle();
    }

    private readonly IPostHogClient _postHogClient = Substitute.For<IPostHogClient>();
    private readonly PostHogProductAnalytics _analytics;

    public PostHogProductAnalyticsTests() =>
        _analytics = new PostHogProductAnalytics(
            _postHogClient, Substitute.For<ILogger<PostHogProductAnalytics>>());

    [Fact]
    public void CaptureUserEvent_SendsUserIdAsDistinctIdWithPersonProperties()
    {
        var userId = Guid.NewGuid();

        _analytics.CaptureUserEvent(userId, "subscription_started", "Pro");

        var arguments = _postHogClient.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(IPostHogClient.Capture))
            .GetArguments();

        arguments[0].Should().Be(userId.ToString());
        arguments[1].Should().Be("subscription_started");

        var properties = arguments[2].Should().BeAssignableTo<Dictionary<string, object>>().Subject;
        var personProperties = properties["$set"].Should().BeAssignableTo<Dictionary<string, object>>().Subject;
        personProperties["plan"].Should().Be("Pro");
        personProperties.Should().HaveCount(1);
        properties["$unset"].Should().BeEquivalentTo(new[] { "isYearlyPro" });
    }

    [Fact]
    public void CaptureUserEvent_DoesNotStampAnExplicitTimestamp()
    {
        _analytics.CaptureUserEvent(Guid.NewGuid(), "signup_completed", "Free");

        var arguments = _postHogClient.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(IPostHogClient.Capture))
            .GetArguments();

        arguments[^1].Should().BeNull();
    }

    [Fact]
    public void CaptureUserEvent_WithEventProperties_PreservesMetricDimensions()
    {
        _analytics.CaptureUserEvent(
            Guid.NewGuid(),
            "streak_repair_spent",
            "Pro",
            new Dictionary<string, object>
            {
                ["missed_date"] = "2026-08-21",
                ["remaining_bank"] = 1
            });

        var arguments = _postHogClient.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(IPostHogClient.Capture))
            .GetArguments();
        var properties = arguments[2].Should().BeAssignableTo<Dictionary<string, object>>().Subject;

        properties["missed_date"].Should().Be("2026-08-21");
        properties["remaining_bank"].Should().Be(1);
        properties.Should().ContainKey("$set");
        properties.Should().ContainKey("$unset");
    }

    [Fact]
    public void CaptureUserEvent_IncludesEventPropertiesBesidePersonProperties()
    {
        _analytics.CaptureUserEvent(
            Guid.NewGuid(),
            "chat_metrics_card_emitted",
            "Free",
            new Dictionary<string, object>
            {
                ["platform"] = "android",
                ["chip_present"] = true
            });

        var arguments = _postHogClient.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(IPostHogClient.Capture))
            .GetArguments();
        var properties = arguments[2].Should().BeAssignableTo<Dictionary<string, object>>().Subject;

        properties["platform"].Should().Be("android");
        properties["chip_present"].Should().Be(true);
        properties.Should().ContainKey("$set");
        properties.Should().ContainKey("$unset");
    }

    [Fact]
    public void CaptureAggregateEvent_UsesFixedIdentitiesForTheNewAndThePreviousNameAndOnlyAggregateDimensions()
    {
        _analytics.CaptureAggregateEvent(
            "ai_crisis_resources_shown",
            new Dictionary<string, object>
            {
                ["count"] = 1,
                ["locale"] = "pt",
                ["delivery_path"] = "stream"
            });

        var calls = _postHogClient.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IPostHogClient.Capture))
            .Select(call => call.GetArguments())
            .ToList();
        calls.Select(arguments => (arguments[0], arguments[1])).Should().Equal(
            ((object?)"aggregate:ai_crisis_resources", (object?)"ai_crisis_resources_shown"),
            ("aggregate:astra_crisis_resources", "astra_crisis_resources_shown"));
        foreach (var arguments in calls)
        {
            var properties = arguments[2].Should().BeAssignableTo<Dictionary<string, object>>().Subject;
            properties.Should().HaveCount(3);
            properties["count"].Should().Be(1);
            properties["locale"].Should().Be("pt");
            properties["delivery_path"].Should().Be("stream");
        }
    }
}
