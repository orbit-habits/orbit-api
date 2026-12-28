using FluentAssertions;
using NSubstitute;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Services;

public class OrbitPersonaTests
{
    [Fact]
    public void EachSentenceOfToday_HasTheSamePersona()
    {
        foreach (var prompt in new[] { AiSummaryService.SystemPrompt, AiProactiveCheckinMessageService.SystemPrompt })
            prompt.Should().StartWith("You are Orbit, a warm friend").And.NotContain("Astra")
                .And.Contain("Orbit is masculine in Brazilian Portuguese (o Orbit, do Orbit, ele)").And.NotContain("feminine");
    }

    [Fact]
    public void SlipAlertPrompt_NamesOnlyOrbitAsAProductName()
    {
        var prompt = AiSlipAlertMessageService.BuildPrompt("Smoking", DayOfWeek.Monday, 20, "en");

        prompt.Should().Contain("product names (Orbit)").And.NotContain("Astra");
    }

    [Fact]
    public async Task ProactivePushJob_SendsThePushWithTheTitleOrbit()
    {
        var push = Substitute.For<IPushNotificationService>();
        var userId = Guid.NewGuid();

        await new ProactivePushJob(push).ExecuteAsync(userId, "Body", CancellationToken.None);

        await push.Received(1).SendToUserAsync(userId, "Orbit", "Body", "/chat", CancellationToken.None);
    }
}
