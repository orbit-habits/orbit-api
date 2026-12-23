using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;

namespace Orbit.Infrastructure.Tests.Configuration;

/// <summary>
/// Runs the real <c>GenerateOpenApiDocuments</c> target of <c>Orbit.Api</c>, the one that each build of the API and of
/// the test projects runs. A startup hook holds the document generator for longer than the two minutes after which
/// <c>dotnet-getdocument</c> kills it, as a busy machine does
/// (https://github.com/dotnet/aspnetcore/blob/release/10.0/src/Tools/dotnet-getdocument/src/Exe.cs).
/// </summary>
public sealed class OpenApiBuildGenerationTests
{
    private static readonly TimeSpan SlowStart = TimeSpan.FromSeconds(130);

    private static readonly string[] Documents =
        ["openapi.json", "openapi_v1-r2.json", "openapi_v2-r2.json", "openapi_v2.json"];

    [Fact]
    public async Task GenerateOpenApiDocuments_GeneratorStartsSlowerThanTwoMinutes_WritesEveryDocument()
    {
        var root = Root();
        var configuration = Path.GetFileName(Path.GetDirectoryName(
            Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)))!;
        File.Exists(Path.Combine(root, "src", "Orbit.Api", "bin", configuration, "net10.0", "Orbit.Api.dll"))
            .Should().BeTrue("the test project builds Orbit.Api in the {0} configuration", configuration);

        var work = Directory.CreateTempSubdirectory("orbit-openapi-slow-");
        try
        {
            var hook = Path.Combine(work.FullName, "OrbitSlowDocumentGenerator.dll");
            WriteSlowStartHook(hook);
            var output = Path.Combine(work.FullName, "documents");

            var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in new[]
            {
                "msbuild", Path.Combine("src", "Orbit.Api", "Orbit.Api.csproj"), "-nologo", "-nodeReuse:false",
                "-maxCpuCount:1", "-target:GenerateOpenApiDocuments", $"-property:Configuration={configuration}",
                $"-property:OpenApiDocumentsDirectory={output}",
                $"-property:_OpenApiDocumentsCache={Path.Combine(work.FullName, "Orbit.Api.OpenApiFiles.cache")}",
            })
                startInfo.ArgumentList.Add(argument);
            startInfo.Environment["DOTNET_STARTUP_HOOKS"] = hook;
            startInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
            startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";

            var stopwatch = Stopwatch.StartNew();
            using var process = Process.Start(startInfo)!;
            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }

            var log = await standardOutput + await standardError;
            process.ExitCode.Should().Be(0, log);
            stopwatch.Elapsed.Should().BeGreaterThan(SlowStart, "the startup hook must hold the generator");
            Directory.GetFiles(output, "openapi*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal)
                .Should().Equal(Documents);
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Writes a startup hook (https://github.com/dotnet/runtime/blob/main/docs/design/features/host-startup-hook.md)
    /// that sleeps only in the <c>GetDocument.Insider</c> process, so MSBuild and <c>dotnet-getdocument</c> start at
    /// once and the two-minute clock of <c>dotnet-getdocument</c> runs during the sleep.
    /// </summary>
    private static void WriteSlowStartHook(string path)
    {
        var assembly = new PersistedAssemblyBuilder(
            new AssemblyName("OrbitSlowDocumentGenerator"), typeof(object).Assembly);
        var module = assembly.DefineDynamicModule("OrbitSlowDocumentGenerator");
        var type = module.DefineType(
            "StartupHook", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class);
        var initialize = type.DefineMethod(
            "Initialize", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        var il = initialize.GetILGenerator();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Call, typeof(Environment).GetProperty(nameof(Environment.CommandLine))!.GetMethod!);
        il.Emit(OpCodes.Ldstr, "GetDocument.Insider");
        il.Emit(OpCodes.Callvirt, typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])!);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldc_I4, (int)SlowStart.TotalMilliseconds);
        il.Emit(OpCodes.Call, typeof(Thread).GetMethod(nameof(Thread.Sleep), [typeof(int)])!);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ret);
        type.CreateType();
        assembly.Save(path);
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orbit.slnx")))
            directory = directory.Parent;
        return directory!.FullName;
    }
}
