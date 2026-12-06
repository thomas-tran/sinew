using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sinew.Analyzers.CodeFixes;

/// <summary>The blocking forms SNW0201 reports and, for each, the expression that would be awaited instead.</summary>
internal static class BlockingForm
{
    /// <summary>
    /// <c>t.Result</c>, <c>t.Wait()</c>, <c>t.GetAwaiter().GetResult()</c> and <c>Task.WaitAll(...)</c> have an exact
    /// await. <c>Wait</c> with a timeout, <c>WaitAny</c> (it returns an index) and a stored awaiter do not.
    /// </summary>
    public static bool TryGetAwaited(ExpressionSyntax blocking, SemanticModel model, CancellationToken ct, out ExpressionSyntax awaited)
    {
        awaited = blocking;
        switch (blocking)
        {
            case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Result" } result:
                awaited = result.Expression;
                return true;

            case InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0, Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Wait" } wait } invocation
                when invocation.Parent is ExpressionStatementSyntax:
                awaited = wait.Expression;
                return true;

            case InvocationExpressionSyntax
            {
                ArgumentList.Arguments.Count: 0,
                Expression: MemberAccessExpressionSyntax
                {
                    Name.Identifier.ValueText: "GetResult",
                    Expression: InvocationExpressionSyntax
                    {
                        ArgumentList.Arguments.Count: 0,
                        Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "GetAwaiter" } getAwaiter,
                    },
                },
            }:
                awaited = getAwaiter.Expression;
                return true;

            case InvocationExpressionSyntax { Parent: ExpressionStatementSyntax } waitAll
                when IsWaitAllWithoutTimeout(waitAll, model, ct):
                awaited = WhenAll(waitAll);
                return true;

            default:
                return false;
        }
    }

    // WaitAll's other overloads take a timeout or a cancellation token, which WhenAll has no parameter for.
    private static bool IsWaitAllWithoutTimeout(InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken ct) =>
        model.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol { Name: "WaitAll", Parameters.Length: 1 };

    private static InvocationExpressionSyntax WhenAll(InvocationExpressionSyntax waitAll)
    {
        var whenAll = SyntaxFactory.IdentifierName("WhenAll");
        return waitAll.WithExpression(waitAll.Expression switch
        {
            MemberAccessExpressionSyntax access => access.WithName(whenAll.WithTriviaFrom(access.Name)),
            var other => whenAll.WithTriviaFrom(other),
        });
    }
}
