using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

namespace Orbit.Analyzers.Tests;

public sealed class EmptyCatchAnalyzerTests
{
    [Fact]
    public Task Flags_An_Empty_Catch() => VerifyAnalyzerAsync("""
        using System;
        using System.Threading.Tasks;

        public sealed class McpProductionHost(Task run) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                try { await run; }
                {|ORBIT0010:catch|} (OperationCanceledException) { }
            }
        }
        """);

    [Fact]
    public Task Flags_A_Catch_That_Holds_Only_A_Comment() => VerifyAnalyzerAsync("""
        using System;

        public sealed class Parser
        {
            public void Parse(string text)
            {
                try { int.Parse(text); }
                {|ORBIT0010:catch|} (FormatException)
                {
                    // A text that is not a number stays unset. https://example.com/issues/1
                }
                try { int.Parse(text); }
                {|ORBIT0010:catch|} (FormatException) { /* ignored */ }
            }
        }
        """);

    [Fact]
    public Task Flags_A_Filtered_Empty_Catch() => VerifyAnalyzerAsync("""
        using System;
        using System.Threading;

        public sealed class Stream
        {
            public void Read(CancellationToken token)
            {
                try { token.ThrowIfCancellationRequested(); }
                {|ORBIT0010:catch|} (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }
        """);

    [Fact]
    public Task Flags_A_General_Empty_Catch() => VerifyAnalyzerAsync("""
        using System;

        public sealed class Runner
        {
            public void Run(Action action)
            {
                try { action(); }
                {|ORBIT0010:catch|} { }
                try { action(); }
                {|ORBIT0010:catch|} (Exception) { }
            }
        }
        """);

    [Fact]
    public Task Flags_A_Catch_With_Only_An_Empty_Statement() => VerifyAnalyzerAsync("""
        using System;

        public sealed class Runner
        {
            public void Run(Action action)
            {
                try { action(); }
                {|ORBIT0010:catch|} (Exception) { ; }
                try { action(); }
                {|ORBIT0010:catch|} (Exception) { ;; }
            }
        }
        """);

    [Fact]
    public Task Ignores_A_Catch_With_A_Statement() => VerifyAnalyzerAsync("""
        using System;

        public sealed class Runner
        {
            private bool _failed;

            public int Run(Action action)
            {
                try { action(); }
                catch (ArgumentException error) { Console.WriteLine(error.Message); }
                try { action(); }
                catch (FormatException) { return 0; }
                try { action(); }
                catch (InvalidOperationException) { throw; }
                try { action(); }
                catch (Exception) { _failed = true; }
                try { action(); }
                finally { }
                return _failed ? 1 : 2;
            }
        }
        """);

    [Fact]
    public Task Reports_In_A_Non_Test_Assembly() => VerifyAnalyzerAsync("""
        using System;

        public sealed class Runner
        {
            public void Run(Action action)
            {
                try { action(); }
                {|ORBIT0010:catch|} (Exception) { }
            }
        }
        """, "Orbit.Api");

    private static Task VerifyAnalyzerAsync(string source, string assemblyName = "Orbit.Infrastructure.Tests")
    {
        var test = new CSharpAnalyzerTest<EmptyCatchAnalyzer, DefaultVerifier>
        {
            TestCode = source,
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
        };
        test.SolutionTransforms.Add((solution, projectId) => solution.WithProjectAssemblyName(projectId, assemblyName));
        return test.RunAsync();
    }
}
