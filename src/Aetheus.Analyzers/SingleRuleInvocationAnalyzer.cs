// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Aetheus.Analyzers;

/// <summary>
/// Base of the analyzers that report one rule on method invocations: they skip generated code, run
/// concurrently and look at every invocation expression, and the query analyzers (PRM003, PRM004) read the
/// query source of the call the same way.
/// </summary>
public abstract class SingleRuleInvocationAnalyzer(DiagnosticDescriptor rule) : DiagnosticAnalyzer
{
    public sealed override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [rule];

    public sealed override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
    }

    /// <summary>Called for every invocation expression of the compilation.</summary>
    protected abstract void AnalyzeInvocation(SyntaxNodeAnalysisContext context);

    /// <summary>The query the method is called on: the receiver of an extension method called as one
    /// (<c>query.Include(...)</c>), else its first argument (<c>Queryable.Take(query, 5)</c>), else the receiver.</summary>
    protected static ExpressionSyntax QuerySource(
        IMethodSymbol method, InvocationExpressionSyntax invocation, MemberAccessExpressionSyntax memberAccess) =>
        method.ReducedFrom is not null
            ? memberAccess.Expression
            : invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression ?? memberAccess.Expression;
}
