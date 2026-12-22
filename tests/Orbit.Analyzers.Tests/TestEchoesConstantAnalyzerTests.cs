using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

namespace Orbit.Analyzers.Tests;

public sealed class TestEchoesConstantAnalyzerTests
{
    private const string ProductionAssembly = "Orbit.Domain";
    private const string TestAssembly = "Orbit.Domain.Tests";

    private const string ProductionSource = """
        public static class Limits
        {
            public const int Max = 100;
            public const int Min = -1;
            public const bool Enabled = true;
            public const string? Missing = null;
            public static readonly decimal Price = 9.9m;
            public static readonly int[] Steps = new[] { 1 };
            public static readonly nint Handle = 0;
            public static int Mutable = 100;
            public static int Computed => 100;
        }

        public static class ApiVersions
        {
            public static readonly string Current = "v2";
        }

        public static class HabitRankingPeriodRange
        {
            public static (System.DateOnly From, System.DateOnly ToExclusive) Resolve(string window, int months, System.DateOnly today) => (today, today);
        }

        public sealed record HabitResult(Habit Value);
        public sealed class Habit
        {
            public int InstanceCompute(int x) => x + 1;
            public int CreateNote(int x) => x;
            public static Habit Build(int x) => new Habit();
            public static HabitResult Create(string title) => new HabitResult(new Habit());
        }

        public static class Prod
        {
            public static int Compute(int x) => x * 2;
            public static string Label(int x) => "v" + x;
            public static (int A, int B) Range(int x) => (x, x + 1);
            public static System.Threading.Tasks.Task<int> ComputeAsync(int x) => System.Threading.Tasks.Task.FromResult(x);
            public static void Touch() { }
            public static System.Threading.Tasks.Task Track(int x) => System.Threading.Tasks.Task.CompletedTask;
            public static System.Threading.Tasks.Task RunAsync() => System.Threading.Tasks.Task.CompletedTask;
            public static Habit CreateDraft() => new Habit();
            public static Habit Parse(string s) => new Habit();
            public static Habit FromSlug(string s) => new Habit();
            public static Habit NewItem() => new Habit();
            public static Habit Empty() => new Habit();
            public static Habit Of(int x) => new Habit();
            public static Habit WithTitle(string s) => new Habit();
        }

        public static class ProdExtensions { public static int ComputeScore(this Habit habit) => 5; }
        """;

    private const string AssertionStubs = """
        namespace Xunit
        {
            public static class Assert
            {
                public static void Equal<T>(T expected, T actual) { }
                public static void Equivalent(object? expected, object? actual) { }
                public static void NotEqual<T>(T expected, T actual) { }
            }
        }
        public static class LocalAssert
        {
            public static void Equal<T>(T expected, T actual) { }
            public static void Equivalent(object? expected, object? actual) { }
        }

        public static class AssertionExtensions
        {
            public static Assertion<T> Should<T>(this T subject) => new Assertion<T>();
            public static Assertion<T> Should<T>(this T subject, int ignored) => new Assertion<T>();
        }

        public sealed class Assertion<T>
        {
            public void Be(T expected, string because = "") { }
            public void BeEquivalentTo<TExpectation>(TExpectation expected) { }
            public void BeSameAs(object? expected) { }
            public void NotBe(T expected) { }
        }
        """;

    [Fact]
    public Task Flags_A_Production_Const_Asserted_Equal_To_A_Literal()
    {
        const string source = """
            public sealed class LimitsTests
            {
                public void Max() => {|ORBIT0006:Limits.Max.Should().Be(100)|};

                public void Reason() => {|ORBIT0006:Limits.Max.Should().Be(100, "the ticket says so")|};

                public void Negative() => {|ORBIT0006:Limits.Min.Should().Be(-1)|};

                public void Flag() => {|ORBIT0006:Limits.Enabled.Should().Be(true)|};

                public void Empty() => {|ORBIT0006:(Limits.Missing).Should().Be(null)|};
            }
            """;

        return VerifyAnalyzerAsync(source, TestAssembly);
    }

    [Fact]
    public Task Flags_A_Production_Static_Readonly_Value_In_Each_Argument_Order_Of_Assert_Equal()
    {
        const string source = """
            using Xunit;

            public sealed class VersionTests
            {
                public void LiteralFirst() => {|ORBIT0006:Assert.Equal("v2", ApiVersions.Current)|};

                public void SubjectFirst() => {|ORBIT0006:Assert.Equal(ApiVersions.Current, "v2")|};

                public void Number() => {|ORBIT0006:Assert.Equal(9.9m, Limits.Price)|};

                public void Fluent() => {|ORBIT0006:ApiVersions.Current.Should().Be("v2")|};
            }
            """;

        return VerifyAnalyzerAsync(source, TestAssembly);
    }

    [Fact]
    public Task Allows_A_Value_That_The_Code_Computes()
    {
        const string source = """
            using Xunit;

            public sealed class Result
            {
                public int Value { get; } = 100;
            }

            public sealed class ResultTests
            {
                public void Value(Result result) => result.Value.Should().Be(100);

                public void Property() => Limits.Computed.Should().Be(100);

                public void Mutable() => Assert.Equal(100, Limits.Mutable);

                public void Element() => Limits.Steps[0].Should().Be(1);
            }
            """;

        return VerifyAnalyzerAsync(source, TestAssembly);
    }

    [Fact]
    public Task Allows_A_Static_Readonly_Field_That_Is_Not_String_Or_Numeric()
    {
        const string source = """
            public sealed class NonPrimitiveReadonlyTests
            {
                public void ArrayReference() => Limits.Steps.Should().Be(null);

                public void NativeInt() => Limits.Handle.Should().Be(0);
            }
            """;

        return VerifyAnalyzerAsync(source, TestAssembly);
    }

    [Fact]
    public Task Allows_A_Comparison_That_Is_Not_Equality_With_A_Literal()
    {
        const string source = """
            using Xunit;

            public sealed class LimitsTests
            {
                public void Against(int actual) => Assert.Equal(Limits.Max, actual);

                public void Fluent(int actual) => actual.Should().Be(Limits.Max);

                public void Different() => Limits.Max.Should().NotBe(0);

                public void DifferentAssert() => Assert.NotEqual(0, Limits.Max);
            }
            """;

        return VerifyAnalyzerAsync(source, TestAssembly);
    }

    [Fact]
    public Task Allows_A_Const_That_The_Test_Project_Declares()
    {
        const string source = """
            public static class Expected
            {
                public const int Max = 100;
                public static int Compute(int x) => x * 2;
            }

            public sealed class ExpectedTests
            {
                public void Max() => Expected.Max.Should().Be(100);
                public void Method(int actual) => actual.Should().Be(Expected.Compute(1));
            }
            """;

        return VerifyAnalyzerAsync(source, TestAssembly);
    }

    [Theory]
    [InlineData("Orbit.Testing.Tests")]
    [InlineData("ThirdParty.Library")]
    public Task Allows_A_Const_From_An_Assembly_That_Is_Not_Orbit_Production(string declaringAssembly)
    {
        const string source = """
            public sealed class LimitsTests
            {
                public void Max() => Limits.Max.Should().Be(100);
                public void Method(int actual) => actual.Should().Be(Prod.Compute(1));
            }
            """;

        return VerifyAnalyzerAsync(source, TestAssembly, declaringAssembly);
    }

    [Fact]
    public Task Allows_The_Same_Assertion_Outside_A_Test_Project()
    {
        const string source = """
            public sealed class StartupCheck
            {
                public void Max() => Limits.Max.Should().Be(100);
                public void Method(int actual) => actual.Should().Be(Prod.Compute(1));
            }
            """;

        return VerifyAnalyzerAsync(source, "Orbit.Api");
    }

    [Fact]
    public Task Flags_The_Pull_Request_1343_Period_Range_Tuple_Fixture() => VerifyAnalyzerAsync("""
        using System;

        public sealed record RankingQuery(DateOnly DateFrom, DateOnly DateToExclusive);
        public sealed record RankingResponse(RankingQuery Query);

        public sealed class GetHabitRankingToolTests
        {
            public void CalendarWindow(string window, RankingResponse response)
            {
                var (from, to) = HabitRankingPeriodRange.Resolve(window, 6, new DateOnly(2026, 5, 1));
                {|ORBIT0006:response.Query.DateFrom.Should().Be(from)|};
                {|ORBIT0006:response.Query.DateToExclusive.Should().Be(to)|};
            }
        }
        """, TestAssembly);

    [Fact]
    public Task Flags_An_Expected_Value_Computed_By_A_Production_Method() => VerifyAnalyzerAsync("""
        using System.Threading.Tasks;
        using Xunit;

        public sealed class ComputedExpectedTests
        {
            public async Task Cases(int actual, string text, Habit habit)
            {
                {|ORBIT0006:actual.Should().Be(Prod.Compute(1))|};
                {|ORBIT0006:actual.Should().BeEquivalentTo(Prod.Compute(1))|};
                {|ORBIT0006:text.Should().BeSameAs(Prod.Label(1))|};
                {|ORBIT0006:actual.Should().Be(habit.ComputeScore())|};
                {|ORBIT0006:Assert.Equal(Prod.Compute(1), actual)|};
                {|ORBIT0006:Assert.Equal(actual, Prod.Compute(1))|};
                {|ORBIT0006:Assert.Equivalent(Prod.Compute(1), actual)|};
                {|ORBIT0006:Assert.Equivalent(actual, Prod.Compute(1))|};
                var one = Prod.Compute(1);
                {|ORBIT0006:actual.Should().Be(one)|};
                var two = one;
                {|ORBIT0006:actual.Should().Be(two)|};
                var three = two;
                {|ORBIT0006:actual.Should().Be(three)|};
                var (left, right) = Prod.Range(1);
                {|ORBIT0006:actual.Should().Be(left)|};
                (int typedLeft, int typedRight) = Prod.Range(1);
                {|ORBIT0006:actual.Should().Be(typedRight)|};
                var awaited = await Prod.ComputeAsync(1);
                {|ORBIT0006:actual.Should().Be(awaited)|};
            }
        }
        """, TestAssembly);

    [Fact]
    public Task Allows_Factories_Framework_Calls_Instance_Calls_Arrange_Calls_And_Four_Hops() => VerifyAnalyzerAsync("""
        using System;
        using System.Linq;
        using System.Threading.Tasks;
        using Xunit;

        public sealed class ValidExpectedTests
        {
            private static bool TryRead(out int value) { value = 1; return true; }

            public void Cases(int actual, Habit habit, Guid id, DateOnly day, Task task, Action action, Func<int, int> fn)
            {
                actual.Should().Be(42);
                habit.Should().BeEquivalentTo(Habit.Create("Walk").Value);
                habit.Should().BeEquivalentTo(Habit.Build(1));
                habit.Should().BeEquivalentTo(Prod.CreateDraft());
                habit.Should().BeEquivalentTo(Prod.Parse("x"));
                habit.Should().BeEquivalentTo(Prod.FromSlug("x"));
                habit.Should().BeEquivalentTo(Prod.NewItem());
                habit.Should().BeEquivalentTo(Prod.Empty());
                habit.Should().BeEquivalentTo(Prod.Of(1));
                habit.Should().BeEquivalentTo(Prod.WithTitle("x"));
                actual.Should().Be(habit.InstanceCompute(1));
                id.Should().Be(Guid.Parse("00000000-0000-0000-0000-000000000001"));
                day.Should().Be(DateOnly.FromDateTime(DateTime.UnixEpoch));
                actual.Should().Be(Math.Max(1, 2));
                actual.Should().Be(Enumerable.Range(1, 3).Sum());
                Action voidCall = () => Prod.Touch();
                action.Should().Be(voidCall);
                var runTask = Prod.RunAsync();
                task.Should().BeSameAs(runTask);
                fn.Should().Be(Prod.Compute);
                var arranged = Prod.Compute(1);
                arranged.Should().Be(2);
                Prod.Compute(1).Should().Be(2);
                var hop1 = Prod.Compute(1);
                var hop2 = hop1;
                var hop3 = hop2;
                var hop4 = hop3;
                actual.Should().Be(hop4);
                var assigned = TryRead(out var fromOut) ? fromOut : Prod.Compute(1);
                actual.Should().Be(fromOut);
                int reassigned;
                reassigned = TryRead(out var assignedOut) ? assignedOut : Prod.Compute(1);
                actual.Should().Be(assignedOut);
                actual.Should().NotBe(Prod.Compute(1));
                Assert.NotEqual(Prod.Compute(1), actual);
                LocalAssert.Equal(Prod.Compute(1), actual);
                LocalAssert.Equivalent(Prod.Compute(1), actual);
                actual.Should(0).Be(Prod.Compute(1));
            }
        }
        """, TestAssembly);

    [Fact]
    public Task Flags_A_Production_Call_In_An_Argument_Of_A_Call_That_Is_Not_An_Orbit_Static_Factory() => VerifyAnalyzerAsync("""
        using System;
        using System.Text;

        public sealed class NestedExpectedTests
        {
            public void Cases(int actual, Habit habit)
            {
                {|ORBIT0006:actual.Should().BeEquivalentTo(habit.CreateNote(Prod.Compute(1)))|};
                {|ORBIT0006:actual.Should().BeEquivalentTo(Guid.Parse(Prod.Label(1)))|};
                {|ORBIT0006:actual.Should().BeEquivalentTo(Prod.Track(Prod.Compute(1)))|};
                {|ORBIT0006:actual.Should().BeEquivalentTo(new StringBuilder(Prod.Compute(1)))|};
                var wrapped = habit.CreateNote(Prod.Compute(1));
                {|ORBIT0006:actual.Should().Be(wrapped)|};
            }
        }
        """, TestAssembly);

    [Fact]
    public Task Allows_A_Production_Call_In_An_Argument_Of_An_Orbit_Static_Factory() => VerifyAnalyzerAsync("""
        public sealed class FactoryArgumentTests
        {
            public void Cases(int actual, Habit habit)
            {
                habit.Should().BeEquivalentTo(Habit.Create(Prod.Label(1)));
                habit.Should().BeEquivalentTo(Habit.Build(Prod.Compute(1)));
                habit.Should().BeEquivalentTo(Habit.Build(Habit.Build(Prod.Compute(1)).InstanceCompute(1)));
                var created = Habit.Create(Prod.Label(1));
                actual.Should().BeEquivalentTo(created.Value);
            }
        }
        """, TestAssembly);

    private static Task VerifyAnalyzerAsync(
        string source, string assemblyName, string declaringAssembly = ProductionAssembly)
    {
        var test = new CSharpAnalyzerTest<TestEchoesConstantAnalyzer, DefaultVerifier>
        {
            TestCode = source,
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
            MarkupOptions = MarkupOptions.UseFirstDescriptor,
        };
        test.TestState.Sources.Add(AssertionStubs);
        test.TestState.AdditionalProjects[declaringAssembly].Sources.Add(ProductionSource);
        test.TestState.AdditionalProjectReferences.Add(declaringAssembly);

        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.Name == declaringAssembly
                ? solution
                : solution.WithProjectAssemblyName(projectId, assemblyName));

        return test.RunAsync();
    }
}
