using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using NSubstitute;

namespace Orbit.Infrastructure.Tests.Extensions;

public class ProductionLogLevelTests
{
    [Theory]
    [InlineData("Orbit.Application.Habits.Commands.SuggestHabitSetupCommandHandler")]
    [InlineData("Orbit.Application.Onboarding.Commands.SuggestOnboardingSetupCommandHandler")]
    public void CommittedProductionConfiguration_KeepsTheSuggestTimingLines(string category)
    {
        using var services = ProductionLogging();

        services.GetRequiredService<ILoggerFactory>().CreateLogger(category)
            .IsEnabled(LogLevel.Debug).Should().BeTrue();
    }

    [Fact]
    public void CommittedProductionConfiguration_KeepsOnlyWarningsOfTheMcpServer()
    {
        using var services = ProductionLogging();

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger<McpServer>();

        logger.IsEnabled(LogLevel.Information).Should().BeFalse();
        logger.IsEnabled(LogLevel.Warning).Should().BeTrue();
    }

    private static ServiceProvider ProductionLogging()
    {
        var apiDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "src/Orbit.Api"));
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(apiDirectory, "appsettings.json"))
            .AddJsonFile(Path.Combine(apiDirectory, "appsettings.Production.json"))
            .Build();
        var sink = Substitute.For<ILogger>();
        sink.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var provider = Substitute.For<ILoggerProvider>();
        provider.CreateLogger(Arg.Any<string>()).Returns(sink);
        return new ServiceCollection()
            .AddLogging(logging => logging.AddConfiguration(configuration.GetSection("Logging")).AddProvider(provider))
            .BuildServiceProvider();
    }
}
