using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

namespace Orbit.Analyzers.Tests;

public sealed class AiLogAtInformationAnalyzerTests
{
    private const string LoggingStubs = """
        namespace Microsoft.Extensions.Logging
        {
            public enum LogLevel { Trace = 0, Debug = 1, Information = 2, Warning = 3, Error = 4, Critical = 5, None = 6 }
            public readonly struct EventId(int id, string? name = null)
            {
                public int Id { get; } = id;
                public string? Name { get; } = name;
                public static implicit operator EventId(int i) => new(i);
            }
            public interface ILogger
            {
                void Log<TState>(LogLevel logLevel, EventId eventId, TState state, System.Exception? exception, System.Func<TState, System.Exception?, string> formatter);
                bool IsEnabled(LogLevel logLevel);
            }
            public interface ILogger<out TCategoryName> : ILogger { }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class LoggerMessageAttribute : System.Attribute
            {
                public LoggerMessageAttribute() { }
                public LoggerMessageAttribute(LogLevel level) => Level = level;
                public LoggerMessageAttribute(LogLevel level, string message) { Level = level; Message = message; }
                public LoggerMessageAttribute(int eventId, LogLevel level, string message) { EventId = eventId; Level = level; Message = message; }
                public int EventId { get; set; }
                public string? EventName { get; set; }
                public LogLevel Level { get; set; } = LogLevel.None;
                public string Message { get; set; } = "";
                public bool SkipEnabledCheck { get; set; }
            }
            public static class LoggerExtensions
            {
                public static void LogDebug(this ILogger logger, string? message, params object?[] args) { }
                public static void LogInformation(this ILogger logger, string? message, params object?[] args) { }
                public static void LogWarning(this ILogger logger, string? message, params object?[] args) { }
                public static void LogError(this ILogger logger, string? message, params object?[] args) { }
                public static void Log(this ILogger logger, LogLevel logLevel, string? message, params object?[] args) { }
            }
        }
        """;

    private const string GeneratedLogSegmentStub = """
        namespace Orbit.Infrastructure.AI;
        public sealed partial class AudioTranscriptionService
        {
            [System.CodeDom.Compiler.GeneratedCode("Microsoft.Extensions.Logging.Generators", "10.0.0.0")]
            private static partial void LogSegment(Microsoft.Extensions.Logging.ILogger logger, float noSpeechProb, float avgLogProb, double durationSeconds, bool dropped) =>
                logger.Log<string>(Microsoft.Extensions.Logging.LogLevel.Information, 2, "generated", null, (s, _) => s);
        }
        """;

    [Fact]
    public Task Flags_PreFix_AudioTranscriptionService_LogSegment_Fixture() => VerifyAnalyzerAsync("""
        using Microsoft.Extensions.Logging;

        namespace Orbit.Infrastructure.AI;

        public sealed partial class AudioTranscriptionService
        {
            [{|ORBIT0011:LoggerMessage(EventId = 2, Level = LogLevel.Information,
                Message = "Audio segment no_speech_prob={NoSpeechProb} avg_logprob={AvgLogProb} duration_s={DurationSeconds} dropped={Dropped}")|}]
            private static partial void LogSegment(ILogger logger, float noSpeechProb, float avgLogProb, double durationSeconds, bool dropped);
        }
        """, "Orbit.Infrastructure", GeneratedLogSegmentStub);

    [Fact]
    public Task Flags_All_Five_Shapes_And_Alias_Across_Ai_Namespaces() => VerifyAnalyzerAsync("""
        using Microsoft.Extensions.Logging;
        using LevelAlias = Microsoft.Extensions.Logging.LogLevel;

        namespace Orbit.Infrastructure.AI
        {
            public sealed class CompletionCaller
            {
                public void Call(ILogger<CompletionCaller> logger) => {|ORBIT0011:logger.LogInformation("Calling AI completion")|};
            }
        }

        namespace Orbit.Application.Chat.Commands
        {
            public sealed partial class ProcessUserChatCommandHandler
            {
                [{|ORBIT0011:LoggerMessage(EventId = 24, Level = LogLevel.Information, Message = "Tool {Name} requested clarification")|}]
                static partial void LogClarificationRequested(ILogger logger, string name);

                public void Write(ILogger logger)
                {
                    {|ORBIT0011:logger.Log(LogLevel.Information, "Tool iteration detail")|};
                    {|ORBIT0011:logger.Log(LevelAlias.Information, "Aliased level detail")|};
                    {|ORBIT0011:logger.Log<string>(LogLevel.Information, 1, "state", null, (s, _) => s)|};
                }
            }
        }

        namespace Orbit.Api.Mcp.Tools
        {
            public sealed partial class HabitTools
            {
                [{|ORBIT0011:LoggerMessage(7, LogLevel.Information, "MCP tool {Tool} called")|}]
                static partial void LogPositional(ILogger logger, string tool);

                [{|ORBIT0011:LoggerMessage(EventId = 8, Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "MCP qualified")|}]
                static partial void LogQualifiedAttribute(ILogger logger);

                [{|ORBIT0011:LoggerMessage(message: "MCP named colon", level: LogLevel.Information, eventId: 9)|}]
                static partial void LogNamedColonAttribute(ILogger logger);

                public void Write(ILogger logger) => {|ORBIT0011:logger.Log(Microsoft.Extensions.Logging.LogLevel.Information, "MCP qualified call")|};
            }
        }
        """, "Orbit.Api");

    [Fact]
    public Task Ignores_Debug_Warning_Error_IsEnabled_And_Same_Named_Methods_In_Ai_Namespaces() => VerifyAnalyzerAsync("""
        using Microsoft.Extensions.Logging;

        namespace Orbit.Infrastructure.AI
        {
            public sealed class CustomSink
            {
                public void LogInformation(string message) { }
                public void Log(LogLevel level, string message) { }
            }

            public sealed partial class AiClient
            {
                [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Debug detail")]
                static partial void LogDebugDetail(ILogger logger);

                [LoggerMessage(2, LogLevel.Warning, "Recoverable AI warning")]
                static partial void LogRecoverableWarning(ILogger logger);

                [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "AI failure")]
                static partial void LogFailure(ILogger logger);

                [LoggerMessage(message: "Debug named colon", level: LogLevel.Debug, eventId: 2)]
                static partial void LogNamedColonDebug(ILogger logger);

                public void Call(ILogger logger, CustomSink sink)
                {
                    if (logger.IsEnabled(LogLevel.Information))
                        logger.LogDebug("Debug under guard");
                    logger.LogWarning("Warning");
                    logger.LogError("Error");
                    logger.Log(LogLevel.Debug, "Debug via Log", LogLevel.Information);
                    logger.Log(LogLevel.Warning, "Warning via Log");
                    logger.Log(LogLevel.Error, "Error via Log");
                    sink.LogInformation("Not ILogger");
                    sink.Log(LogLevel.Information, "Not ILogger");
                }
            }
        }
        """, "Orbit.Infrastructure");

    [Fact]
    public Task Ignores_Information_Logs_Outside_Ai_Namespaces() => VerifyAnalyzerAsync("""
        using Microsoft.Extensions.Logging;

        namespace Orbit.Infrastructure.Services
        {
            public sealed partial class AiUsageSummaryService
            {
                [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "AiUsageSummaryService started")]
                static partial void LogStarted(ILogger logger);
                public void Run(ILogger logger) => logger.LogInformation("Summary");
            }
        }

        namespace Orbit.Api.Controllers
        {
            public sealed partial class ProfileController
            {
                [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "AI summary {State} for user")]
                static partial void LogProfileSetting(ILogger logger, string state);
                public void Save(ILogger logger) => logger.Log(LogLevel.Information, "Saved");
            }
        }

        namespace Orbit.Application.Subscriptions.Commands
        {
            public sealed partial class HandleWebhookCommand
            {
                [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Stripe webhook received")]
                static partial void LogWebhook(ILogger logger);
                public void Handle(ILogger logger) => logger.LogInformation("Handled");
            }
        }
        """, "Orbit.Api");

    [Fact]
    public Task Flags_Direct_ILogger_Call_When_LoggerExtensions_Is_Absent() => VerifyCustomCompilationAsync("""
        namespace Microsoft.Extensions.Logging
        {
            public enum LogLevel { Debug = 1, Information = 2 }
            public interface ILogger
            {
                void Log<TState>(LogLevel logLevel, int eventId, TState state, System.Exception? exception, System.Func<TState, System.Exception?, string> formatter);
            }
        }

        namespace Orbit.Infrastructure.AI
        {
            public sealed class DirectLoggerCaller
            {
                public void Write(Microsoft.Extensions.Logging.ILogger logger) =>
                    {|ORBIT0011:logger.Log<string>(Microsoft.Extensions.Logging.LogLevel.Information, 1, "state", null, (s, _) => s)|};
            }
        }
        """, "Orbit.Infrastructure");

    [Fact]
    public async Task Ignores_Compilations_Without_A_Constant_LogLevel_Information_Field()
    {
        await VerifyCustomCompilationAsync("""
            namespace Orbit.Infrastructure.AI
            {
                public sealed class NoLoggingReference
                {
                    public void LogInformation(string message) { }
                    public void Call() => LogInformation("local");
                }
            }
            """, "Orbit.Infrastructure");

        await VerifyCustomCompilationAsync("""
            namespace Microsoft.Extensions.Logging
            {
                public enum LogLevel { Debug = 1 }
            }

            namespace Orbit.Infrastructure.AI
            {
                public sealed class MissingInformationMember
                {
                    public void Call(Microsoft.Extensions.Logging.LogLevel level) { }
                }
            }
            """, "Orbit.Infrastructure");

        await VerifyCustomCompilationAsync("""
            namespace Microsoft.Extensions.Logging
            {
                public sealed class LogLevel
                {
                    public static readonly LogLevel Information = new();
                }
                public interface ILogger
                {
                    void Log(LogLevel logLevel, string message);
                }
            }

            namespace Orbit.Infrastructure.AI
            {
                public sealed class NonConstantInformationMember
                {
                    public void Write(Microsoft.Extensions.Logging.ILogger logger) =>
                        logger.Log(null, "not information");
                }
            }
            """, "Orbit.Infrastructure");
    }

    [Fact]
    public Task Ignores_Generated_And_Migration_Files_In_Ai_Namespaces() => VerifyAnalyzerWithExtraFilesAsync(
        """
        using Microsoft.Extensions.Logging;

        namespace Orbit.Infrastructure.AI;

        public sealed partial class GeneratedAiHost
        {
            public void Run(ILogger logger) => logger.LogDebug("handwritten");
        }
        """,
        "Orbit.Infrastructure",
        ("/src/Orbit.Infrastructure/Migrations/20260101000000_AiMigration.cs", """
            using Microsoft.Extensions.Logging;
            namespace Orbit.Infrastructure.AI;
            public sealed class AiMigrationLog
            {
                public void Up(ILogger logger) => logger.LogInformation("migration");
            }
            """),
        ("GeneratedAiHost.Designer.cs", """
            using Microsoft.Extensions.Logging;
            namespace Orbit.Infrastructure.AI;
            public sealed partial class GeneratedAiHost
            {
                [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "designer")]
                static partial void LogDesigner(ILogger logger);
                static partial void LogDesigner(ILogger logger) => logger.LogInformation("designer");
            }
            """),
        ("GeneratedAiHost.g.cs", """
            using Microsoft.Extensions.Logging;
            namespace Orbit.Infrastructure.AI;
            public sealed partial class GeneratedAiHost
            {
                public void FromG(ILogger logger) => logger.LogInformation("g");
            }
            """),
        ("GeneratedAiHost.g.i.cs", """
            using Microsoft.Extensions.Logging;
            namespace Orbit.Infrastructure.AI;
            public sealed partial class GeneratedAiHost
            {
                public void FromGi(ILogger logger) => logger.LogInformation("gi");
            }
            """),
        ("GeneratedAiHost.generated.cs", """
            using Microsoft.Extensions.Logging;
            namespace Orbit.Infrastructure.AI;
            public sealed partial class GeneratedAiHost
            {
                public void FromGenerated(ILogger logger) => logger.LogInformation("generated");
            }
            """));

    private static Task VerifyAnalyzerAsync(string source, string assemblyName, string? generatedSource = null) =>
        generatedSource is null
            ? VerifyAnalyzerWithExtraFilesAsync(source, assemblyName)
            : VerifyAnalyzerWithExtraFilesAsync(source, assemblyName, ("LoggerMessage.g.cs", generatedSource));

    private static Task VerifyAnalyzerWithExtraFilesAsync(
        string source,
        string assemblyName,
        params (string FilePath, string Content)[] extraFiles)
    {
        var test = new CSharpAnalyzerTest<AiLogAtInformationAnalyzer, DefaultVerifier>
        {
            TestCode = source,
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
        };
        test.TestState.Sources.Add(LoggingStubs);
        foreach (var (filePath, content) in extraFiles)
            test.TestState.Sources.Add((filePath, content));
        test.SolutionTransforms.Add((solution, projectId) => solution.WithProjectAssemblyName(projectId, assemblyName));
        return test.RunAsync();
    }

    private static Task VerifyCustomCompilationAsync(string source, string assemblyName)
    {
        var test = new CSharpAnalyzerTest<AiLogAtInformationAnalyzer, DefaultVerifier>
        {
            TestCode = source,
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
        };
        test.SolutionTransforms.Add((solution, projectId) => solution.WithProjectAssemblyName(projectId, assemblyName));
        return test.RunAsync();
    }
}
