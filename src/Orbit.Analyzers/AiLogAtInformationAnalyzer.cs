using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Orbit.Analyzers;

/// <summary>
/// Reports an Information-level log write in AI code (<c>Orbit.Infrastructure.AI</c>, <c>Orbit.Application.Chat*</c>,
/// and <c>Orbit.Api.Mcp*</c>). It has no attribute or comment opt-out. An <c>.editorconfig</c> section is the only exception.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AiLogAtInformationAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "ORBIT0011";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "AI call detail logged at Information level",
        "This log writes AI call detail at Information level (CODING_STANDARDS.md CODE-3). Write it at Debug.",
        "Reliability",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "AI call detail runs on each turn, tool call or segment. Write it at Debug and reserve Information for rare business events.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var logLevelType = context.Compilation.GetTypeByMetadataName("Microsoft.Extensions.Logging.LogLevel");
        var infoField = logLevelType?.GetMembers("Information").OfType<IFieldSymbol>().FirstOrDefault();
        if (logLevelType is null || infoField is null || !infoField.HasConstantValue)
            return;

        var infoValue = infoField.ConstantValue;
        var attributeType = context.Compilation.GetTypeByMetadataName("Microsoft.Extensions.Logging.LoggerMessageAttribute");
        var extensionsType = context.Compilation.GetTypeByMetadataName("Microsoft.Extensions.Logging.LoggerExtensions");
        var loggerType = context.Compilation.GetTypeByMetadataName("Microsoft.Extensions.Logging.ILogger");

        if (attributeType is not null)
        {
            context.RegisterSyntaxNodeAction(
                c => AnalyzeAttribute(c, attributeType, logLevelType, infoValue),
                SyntaxKind.Attribute);
        }

        if (extensionsType is not null || loggerType is not null)
        {
            context.RegisterSyntaxNodeAction(
                c => AnalyzeInvocation(c, extensionsType, loggerType, logLevelType, infoValue),
                SyntaxKind.InvocationExpression);
        }
    }

    private static void AnalyzeAttribute(
        SyntaxNodeAnalysisContext context,
        INamedTypeSymbol attributeType,
        INamedTypeSymbol logLevelType,
        object? infoValue)
    {
        var attribute = (AttributeSyntax)context.Node;
        if (attribute.ArgumentList is not { Arguments.Count: > 0 } argumentList
            || IsGeneratedFile(attribute.SyntaxTree.FilePath)
            || !IsAiNamespace(context.ContainingSymbol?.ContainingNamespace)
            || context.SemanticModel.GetSymbolInfo(attribute, context.CancellationToken).Symbol is not IMethodSymbol ctor
            || !SymbolEqualityComparer.Default.Equals(ctor.ContainingType, attributeType))
        {
            return;
        }

        for (var i = 0; i < argumentList.Arguments.Count; i++)
        {
            var arg = argumentList.Arguments[i];
            if (IsAttributeLevelArgument(ctor, arg, i, logLevelType)
                && SymbolEqualityComparer.Default.Equals(context.SemanticModel.GetTypeInfo(arg.Expression, context.CancellationToken).Type, logLevelType)
                && context.SemanticModel.GetConstantValue(arg.Expression, context.CancellationToken) is { HasValue: true } constant
                && Equals(constant.Value, infoValue))
            {
                context.ReportDiagnostic(Diagnostic.Create(Rule, attribute.GetLocation()));
                return;
            }
        }
    }

    private static void AnalyzeInvocation(
        SyntaxNodeAnalysisContext context,
        INamedTypeSymbol? extensionsType,
        INamedTypeSymbol? loggerType,
        INamedTypeSymbol logLevelType,
        object? infoValue)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        if (GetInvokedMethodName(invocation.Expression) is not ("LogInformation" or "Log")
            || IsGeneratedFile(invocation.SyntaxTree.FilePath)
            || !IsAiNamespace(context.ContainingSymbol?.ContainingNamespace)
            || context.SemanticModel.GetOperation(invocation, context.CancellationToken) is not IInvocationOperation operation)
        {
            return;
        }

        var containingType = operation.TargetMethod.ContainingType;
        if (!SymbolEqualityComparer.Default.Equals(containingType, extensionsType)
            && !SymbolEqualityComparer.Default.Equals(containingType, loggerType))
        {
            return;
        }

        var isInfo = operation.TargetMethod.Name == "LogInformation"
            || operation.Arguments.Any(arg =>
                SymbolEqualityComparer.Default.Equals(arg.Parameter?.Type, logLevelType)
                && arg.Value.ConstantValue is { HasValue: true } constant
                && Equals(constant.Value, infoValue));
        if (isInfo)
            context.ReportDiagnostic(Diagnostic.Create(Rule, invocation.GetLocation()));
    }

    private static bool IsAiNamespace(INamespaceSymbol? ns)
    {
        if (ns is null || ns.IsGlobalNamespace)
            return false;

        var name = ns.ToDisplayString();
        return name == "Orbit.Infrastructure.AI"
            || name == "Orbit.Application.Chat"
            || name.StartsWith("Orbit.Application.Chat.", StringComparison.Ordinal)
            || name == "Orbit.Api.Mcp"
            || name.StartsWith("Orbit.Api.Mcp.", StringComparison.Ordinal);
    }

    private static bool IsAttributeLevelArgument(
        IMethodSymbol ctor, AttributeArgumentSyntax arg, int index, INamedTypeSymbol logLevelType)
    {
        if (arg.NameEquals is { } nameEquals)
            return nameEquals.Name.Identifier.ValueText == "Level";
        if (arg.NameColon is { } nameColon)
            return SymbolEqualityComparer.Default.Equals(
                ctor.Parameters.FirstOrDefault(p => p.Name == nameColon.Name.Identifier.ValueText)?.Type, logLevelType);

        return index < ctor.Parameters.Length && SymbolEqualityComparer.Default.Equals(ctor.Parameters[index].Type, logLevelType);
    }

    private static bool IsGeneratedFile(string path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        var normalized = path.Replace('\\', '/');
        return normalized.IndexOf("/Migrations/", StringComparison.OrdinalIgnoreCase) >= 0
            || normalized.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetInvokedMethodName(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        _ => null,
    };
}
