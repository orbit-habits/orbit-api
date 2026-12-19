using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Application.Habits.Commands;

namespace Orbit.Infrastructure.Tests;

public class StagingLoggingSettingsTests
{
    [Fact]
    public void CommittedStagingConfiguration_KeepsTheSuggestTimingLine()
    {
        var apiDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "src/Orbit.Api"));
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(apiDirectory, "appsettings.json"))
            .AddJsonFile(Path.Combine(apiDirectory, "appsettings.Staging.json"))
            .Build();
        var sink = Substitute.For<ILogger>();
        sink.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var provider = Substitute.For<ILoggerProvider>();
        provider.CreateLogger(Arg.Any<string>()).Returns(sink);
        using var services = new ServiceCollection()
            .AddLogging(logging => logging.AddConfiguration(configuration.GetSection("Logging")).AddProvider(provider))
            .BuildServiceProvider();

        services.GetRequiredService<ILoggerFactory>()
            .CreateLogger(typeof(SuggestHabitSetupCommandHandler).FullName!)
            .IsEnabled(LogLevel.Debug).Should().BeTrue();
    }
}
