using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Orbit.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TestEchoesConstantAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "ORBIT0006";

    private const int LocalDepth = 3;

    private static readonly string[] FactoryPrefixes = { "Create", "Parse", "From", "New", "Empty", "Of", "With" };

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Test restates production code in its expected value",
        "This test asserts a production constant equal to a literal or computes its expected value with a production method, so it restates the code (CODING_STANDARDS.md LIE-1). Take the expected value from a worked example.",
        "Reliability",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A test that repeats the value of a constant or computes its expected value with a production method cannot find a defect in that code.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        if (!TestAssemblyName.Matches(context.Compilation.AssemblyName))
            return;

        var xunitAssertType = context.Compilation.GetTypeByMetadataName("Xunit.Assert");

        context.RegisterSyntaxNodeAction(
            nodeContext => AnalyzeInvocation(nodeContext, xunitAssertType),
            SyntaxKind.InvocationExpression);
    }

    private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context, INamedTypeSymbol? xunitAssertType)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        if (RestatesInShouldBe(invocation, context.SemanticModel, context.CancellationToken)
            || RestatesInAssertEqual(invocation, xunitAssertType, context.SemanticModel, context.CancellationToken))
        {
            context.ReportDiagnostic(Diagnostic.Create(Rule, invocation.GetLocation()));
        }
    }

    private static bool RestatesInShouldBe(
        InvocationExpressionSyntax invocation, SemanticModel semanticModel, CancellationToken cancellationToken)
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "Be" or "BeEquivalentTo" or "BeSameAs",
                Expression: InvocationExpressionSyntax
                {
                    ArgumentList.Arguments.Count: 0,
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Should" } should,
                },
            })
        {
            return false;
        }

        var arguments = invocation.ArgumentList.Arguments;
        return arguments.Count > 0
            && Restates(should.Expression, arguments[0].Expression, semanticModel, cancellationToken);
    }

    private static bool RestatesInAssertEqual(
        InvocationExpressionSyntax invocation,
        INamedTypeSymbol? xunitAssertType,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        var arguments = invocation.ArgumentList.Arguments;
        if (arguments.Count < 2)
            return false;

        if (semanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol { Name: "Equal" or "Equivalent" } method
            || !SymbolEqualityComparer.Default.Equals(method.ContainingType, xunitAssertType))
        {
            return false;
        }

        var first = arguments[0].Expression;
        var second = arguments[1].Expression;
        return Restates(first, second, semanticModel, cancellationToken)
            || Restates(second, first, semanticModel, cancellationToken);
    }

    private static bool Restates(
        ExpressionSyntax subject,
        ExpressionSyntax expected,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        return (IsLiteral(expected)
                && semanticModel.GetSymbolInfo(Unwrap(subject), cancellationToken).Symbol is IFieldSymbol field
                && IsProductionConstant(field))
            || Reaches(expected, semanticModel, LocalDepth, cancellationToken, (node, symbol) =>
                node is InvocationExpressionSyntax && symbol is IMethodSymbol method && IsProductionMethod(method));
    }

    private static bool Reaches(
        ExpressionSyntax expression,
        SemanticModel model,
        int depth,
        CancellationToken cancellationToken,
        Func<ExpressionSyntax, ISymbol?, bool> match) =>
        expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(node =>
        {
            if (IsFactoryArgument(node, expression, model, cancellationToken))
                return false;

            var symbol = model.GetSymbolInfo(node, cancellationToken).Symbol;
            return match(node, symbol)
                || (depth > 0 && symbol is ILocalSymbol local && local.DeclaringSyntaxReferences.Any(reference =>
                    LocalInitializer(reference.GetSyntax(cancellationToken)) is { } value
                    && Reaches(value, model, depth - 1, cancellationToken, match)));
        });

    private static bool IsFactoryArgument(
        ExpressionSyntax node, ExpressionSyntax root, SemanticModel model, CancellationToken cancellationToken) =>
        node.Ancestors().TakeWhile(ancestor => ancestor != root.Parent).Any(ancestor =>
            ancestor is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call }
            && model.GetSymbolInfo(call, cancellationToken).Symbol is IMethodSymbol { IsStatic: true } method
            && IsOrbitProductionAssembly(method.ContainingAssembly)
            && IsFactory(method));

    private static ExpressionSyntax? LocalInitializer(SyntaxNode syntax) =>
        syntax switch
        {
            VariableDeclaratorSyntax { Initializer.Value: var value } => value,
            SingleVariableDesignationSyntax => syntax.Ancestors()
                .OfType<AssignmentExpressionSyntax>()
                .FirstOrDefault(assignment => assignment.Left.Contains(syntax))?.Right,
            _ => null,
        };

    private static bool IsProductionMethod(IMethodSymbol method) =>
        IsOrbitProductionAssembly(method.ContainingAssembly)
        && (method.IsStatic || method.IsExtensionMethod)
        && !method.ReturnsVoid
        && method.ReturnType.ToDisplayString() != "System.Threading.Tasks.Task"
        && !IsFactory(method);

    private static bool IsFactory(IMethodSymbol method) =>
        SymbolEqualityComparer.Default.Equals(method.ReturnType, method.ContainingType)
        || HasFactoryPrefix(method.Name);

    private static bool HasFactoryPrefix(string name) =>
        FactoryPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

    private static bool IsLiteral(ExpressionSyntax expression)
    {
        var value = Unwrap(expression);
        if (value is PrefixUnaryExpressionSyntax negation && negation.IsKind(SyntaxKind.UnaryMinusExpression))
            return negation.Operand.IsKind(SyntaxKind.NumericLiteralExpression);

        return value.IsKind(SyntaxKind.StringLiteralExpression)
            || value.IsKind(SyntaxKind.NumericLiteralExpression)
            || value.IsKind(SyntaxKind.TrueLiteralExpression)
            || value.IsKind(SyntaxKind.FalseLiteralExpression)
            || value.IsKind(SyntaxKind.NullLiteralExpression);
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;

        return expression;
    }

    private static bool IsProductionConstant(IFieldSymbol field)
    {
        var isFixedValue = field.IsConst
            || (field.IsStatic && field.IsReadOnly && IsStringOrNumeric(field.Type.SpecialType));

        return isFixedValue && IsOrbitProductionAssembly(field.ContainingAssembly);
    }

    private static bool IsOrbitProductionAssembly(IAssemblySymbol assembly) =>
        assembly.Name.StartsWith("Orbit.", StringComparison.Ordinal)
        && !TestAssemblyName.Matches(assembly.Name);

    private static bool IsStringOrNumeric(SpecialType type)
    {
        return type == SpecialType.System_String
            || (type >= SpecialType.System_SByte && type <= SpecialType.System_Double);
    }
}
