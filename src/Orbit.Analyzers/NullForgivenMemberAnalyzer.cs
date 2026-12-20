using System.Collections.Immutable;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Orbit.Analyzers;

/// <summary>
/// Reports a field initialiser, property initialiser, or constructor assignment that sets a member to
/// <c>null!</c>, <c>default!</c>, or <c>default(T)!</c>, in every assembly.
/// Exempts a property with a <c>private set</c> accessor in <c>Orbit.Domain.Entities</c>, which EF Core materialises.
/// It has no attribute or comment opt-out. An <c>.editorconfig</c> section is the only exception.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NullForgivenMemberAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "ORBIT0012";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Member is set to null! or default!",
        "This member is set to null! or default! (CODING_STANDARDS.md CODE-1). Assign it at construction, mark it required, or declare it nullable.",
        "Reliability",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A member outside an EF-materialised Orbit.Domain.Entities property must not hold a null-forgiven null or default value.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterSyntaxNodeAction(AnalyzeSuppression, SyntaxKind.SuppressNullableWarningExpression);
    }

    private static void AnalyzeSuppression(SyntaxNodeAnalysisContext context)
    {
        var suppression = (PostfixUnaryExpressionSyntax)context.Node;
        if (!IsNullOrDefaultLiteral(UnwrapParentheses(suppression.Operand)))
            return;

        ExpressionSyntax value = suppression;
        while (value.Parent is ParenthesizedExpressionSyntax parenthesized)
            value = parenthesized;

        var member = ResolveAssignedMember(value, context.SemanticModel, context.CancellationToken);
        if (member is not null && !IsExemptEntityProperty(member))
            context.ReportDiagnostic(Diagnostic.Create(Rule, value.GetLocation()));
    }

    private static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;
        return expression;
    }

    private static bool IsNullOrDefaultLiteral(ExpressionSyntax expression) =>
        expression.Kind() is SyntaxKind.NullLiteralExpression
            or SyntaxKind.DefaultLiteralExpression
            or SyntaxKind.DefaultExpression;

    private static ISymbol? ResolveAssignedMember(
        ExpressionSyntax value, SemanticModel semanticModel, CancellationToken cancellationToken)
    {
        return value.Parent switch
        {
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property } =>
                semanticModel.GetDeclaredSymbol(property, cancellationToken),
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: FieldDeclarationSyntax } } declarator } =>
                semanticModel.GetDeclaredSymbol(declarator, cancellationToken),
            AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax or ArrowExpressionClauseSyntax } assignment =>
                ResolveConstructorMemberTarget(assignment, semanticModel, cancellationToken),
            _ => null,
        };
    }

    private static ISymbol? ResolveConstructorMemberTarget(
        AssignmentExpressionSyntax assignment, SemanticModel semanticModel, CancellationToken cancellationToken)
    {
        if (semanticModel.GetEnclosingSymbol(assignment.SpanStart, cancellationToken)
            is not IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } constructor)
        {
            return null;
        }

        var target = semanticModel.GetSymbolInfo(assignment.Left, cancellationToken).Symbol;
        return target is IFieldSymbol or IPropertySymbol
            && SymbolEqualityComparer.Default.Equals(target?.ContainingType, constructor.ContainingType)
            ? target
            : null;
    }

    private static bool IsExemptEntityProperty(ISymbol member)
    {
        return member is IPropertySymbol
        {
            DeclaredAccessibility: not Accessibility.Private,
            SetMethod: { IsInitOnly: false, DeclaredAccessibility: Accessibility.Private },
        } property
            && property.ContainingNamespace.ToDisplayString() == "Orbit.Domain.Entities";
    }
}
