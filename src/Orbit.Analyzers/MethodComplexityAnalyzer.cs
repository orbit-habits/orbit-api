using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Orbit.Analyzers;

/// <summary>
/// Reports a method, constructor, or accessor with a cyclomatic complexity over 25. It counts as <c>CA1502</c> does: one for the
/// method, and one for each branch, loop, case, null check, and logical operator, with its lambdas and local functions.
/// <c>CA1502</c> computes every code metric of the whole assembly, generated migrations included, and takes most of the analyzer time.
/// It has no attribute or comment opt-out. An <c>.editorconfig</c> section is the only exception.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MethodComplexityAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "ORBIT0013";

    private const int MaxComplexity = 25;

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Method is too complex",
        "'{0}' has a cyclomatic complexity of {1}, and the limit is 25. Move a part of its branches to a method with its own name.",
        "Maintainability",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A method with more than 25 paths is hard to read and to test.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterOperationBlockAction(AnalyzeBlocks);
    }

    private static void AnalyzeBlocks(OperationBlockAnalysisContext context)
    {
        if (context.OwningSymbol is not IMethodSymbol method)
            return;

        var complexity = 1 + context.OperationBlocks.Sum(block => block.DescendantsAndSelf().Count(AddsPath));
        if (complexity > MaxComplexity)
            context.ReportDiagnostic(Diagnostic.Create(Rule, method.Locations[0], method.Name, complexity));
    }

    private static bool AddsPath(IOperation operation)
    {
        if (operation.IsImplicit)
            return false;

        return operation switch
        {
            ICaseClauseOperation or ICoalesceOperation or IConditionalOperation or IConditionalAccessOperation or ILoopOperation => true,
            IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } => true,
            IBinaryOperation { OperatorKind: BinaryOperatorKind.And or BinaryOperatorKind.Or, Type.SpecialType: SpecialType.System_Boolean } => true,
            _ => false,
        };
    }
}
