using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

namespace Orbit.Analyzers.Tests;

public sealed class NullForgivenMemberAnalyzerTests
{
    [Fact]
    public Task Flags_The_OfferPreparation_Instance() => VerifyAnalyzerAsync("""
        public sealed record OfferPreparation(System.Guid UserId)
        {
            public object Records { get; set; } = {|ORBIT0012:null!|};
        }
        """, "Orbit.Application");

    [Fact]
    public Task Flags_Field_And_Property_Initialisers_For_Null_And_Default_Forms() => VerifyAnalyzerAsync("""
        public sealed class Sample
        {
            private string _nullField = {|ORBIT0012:null!|};
            private string _defaultField = {|ORBIT0012:default!|};
            private string _typedDefaultField = {|ORBIT0012:default(string)!|};
            private string _innerParenField = {|ORBIT0012:(null)!|};
            private string _outerParenField = {|ORBIT0012:(null!)|};
            public string DefaultProperty { get; set; } = {|ORBIT0012:default!|};
            public string TypedDefaultProperty { get; init; } = {|ORBIT0012:default(string)!|};
            public string ParenProperty { get; } = {|ORBIT0012:((null))!|};
        }
        """);

    [Fact]
    public Task Flags_Constructor_Assignments_To_Own_Fields_And_Properties() => VerifyAnalyzerAsync("""
        public sealed class Sample
        {
            private string _field;
            public string Value { get; set; }
            public Sample() { _field = {|ORBIT0012:null!|}; this.Value = {|ORBIT0012:default!|}; }
            public Sample(int _) { this._field = {|ORBIT0012:(null)!|}; Value = {|ORBIT0012:default(string)!|}; }
        }

        public sealed class ExpressionBodiedConstructor
        {
            private string _field;
            public ExpressionBodiedConstructor() => _field = {|ORBIT0012:null!|};
        }

        public sealed class Shared
        {
            private static string _s;
            static Shared() => _s = {|ORBIT0012:null!|};
        }
        """);

    [Fact]
    public Task Flags_Non_Exempt_Members_Inside_And_Outside_Entities_Namespace() => VerifyAnalyzerAsync("""
        namespace Orbit.Domain.Entities
        {
            public sealed class PendingRequest
            {
                private string _field = {|ORBIT0012:null!|};
                private string PrivateAuto { get; set; } = {|ORBIT0012:null!|};
                public string InitOnly { get; init; } = {|ORBIT0012:null!|};
                public string PrivateInit { get; private init; } = {|ORBIT0012:null!|};
                public string PublicSet { get; set; } = {|ORBIT0012:null!|};
                public string ReadOnly { get; } = {|ORBIT0012:null!|};
            }
        }

        namespace Orbit.Domain.Entities.Nested
        {
            public sealed class ChildNamespaceType { public string Title { get; private set; } = {|ORBIT0012:null!|}; }
        }

        namespace Orbit.Infrastructure.Tests.Persistence
        {
            public sealed class World { internal string User { get; private set; } = {|ORBIT0012:null!|}; }
        }
        """);

    [Fact]
    public Task Ignores_Entity_Private_Set_Properties_And_Non_Member_Uses() => VerifyAnalyzerAsync("""
        namespace Orbit.Domain.Entities
        {
            public sealed class AppConfig
            {
                public string Key { get; private set; } = null!;
                internal string Value { get; private set; } = default!;
            }
        }

        namespace Orbit.Application
        {
            public sealed record Payload
            {
                public string Name { get; set; } = "";
                public string? Optional { get; set; } = null;
                public string Present { get; } = Find()!;
                private static string? Find() => "ok";
            }

            public sealed class Other { public string Value { get; set; } = ""; }

            public sealed class Consumer
            {
                private string _value = "";
                public string Value { get; set; } = "";
                public string Computed => null!;

                public Consumer(Other other, bool clone)
                {
                    string local = null!;
                    local = default!;
                    other.Value = null!;
                    if (clone) _ = new Consumer(other, false) { Value = null! };
                }

                public string Run(Payload input)
                {
                    string local = null!;
                    Accept(null!, default!, default(string)!);
                    _ = new Payload { Name = null! };
                    _ = input with { Name = null! };
                    _value = null!;
                    Value = default!;
                    _ = local;
                    return null!;
                }

                private static void Accept(string a, string b, string c) { }
            }
        }
        """, "Orbit.Application");

    private static Task VerifyAnalyzerAsync(string source, string assemblyName = "Orbit.Infrastructure.Tests")
    {
        var test = new CSharpAnalyzerTest<NullForgivenMemberAnalyzer, DefaultVerifier>
        {
            TestCode = source,
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
        };
        test.SolutionTransforms.Add((solution, projectId) =>
        {
            var project = solution.GetProject(projectId)!;
            var options = ((CSharpCompilationOptions)project.CompilationOptions!)
                .WithNullableContextOptions(NullableContextOptions.Enable);
            return solution.WithProjectAssemblyName(projectId, assemblyName).WithProjectCompilationOptions(projectId, options);
        });
        return test.RunAsync();
    }
}
