using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Orbit.Analyzers;

/// <summary>
/// Reports a <c>catch</c> block that holds no statement, or only empty statements, in every assembly.
/// A comment is not a statement, so a comment alone does not handle the exception.
/// It has no attribute or comment opt-out. An <c>.editorconfig</c> section is the only exception.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class EmptyCatchAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "ORBIT0010";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Catch block is empty",
        "This catch block swallows the exception (CODING_STANDARDS.md CODE-1). Handle it: log it, return a fallback value, or let it propagate.",
        "Reliability",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "An empty catch block hides the failure it catches. A comment alone does not handle the exception.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterSyntaxNodeAction(AnalyzeCatch, SyntaxKind.CatchClause);
    }

    private static void AnalyzeCatch(SyntaxNodeAnalysisContext context)
    {
        var clause = (CatchClauseSyntax)context.Node;
        if (clause.Block.Statements.All(statement => statement.IsKind(SyntaxKind.EmptyStatement)))
            context.ReportDiagnostic(Diagnostic.Create(Rule, clause.CatchKeyword.GetLocation()));
    }
}
