using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;

namespace Sinew.Analyzers.CodeFixes;

/// <summary>
/// How one <c>return</c> of a task changes when its method becomes async: a wrapper around a value is unwrapped
/// (<c>return Task.FromResult(x)</c> becomes <c>return x</c>), and a completed task becomes a bare <c>return</c>.
/// </summary>
internal sealed class ReturnRewrite
{
    private readonly ExpressionSyntax _expression;
    private readonly ReturnStatementSyntax? _statement;
    private readonly ExpressionSyntax? _unwrapped;

    private ReturnRewrite(ExpressionSyntax expression, ReturnStatementSyntax? statement, ExpressionSyntax? unwrapped)
    {
        _expression = expression;
        _statement = statement;
        _unwrapped = unwrapped;
    }

    public bool IsUnwrap => _unwrapped is not null;

    public static bool TryCreate(
        ExpressionSyntax expression,
        ReturnStatementSyntax? statement,
        TaskShape shape,
        SemanticModel model,
        CancellationToken ct,
        out ReturnRewrite rewrite)
    {
        rewrite = null!;
        if (shape.ReturnsValue())
        {
            if (!TryGetWrappedValue(expression, model, ct, out var value))
            {
                return false;
            }

            rewrite = new ReturnRewrite(expression, statement, value);
            return true;
        }

        if (statement is null || !IsCompletedTask(expression, shape, model, ct))
        {
            return false;
        }

        rewrite = new ReturnRewrite(expression, statement, unwrapped: null);
        return true;
    }

    public void ApplyTo(DocumentEditor editor)
    {
        if (_unwrapped is not null)
        {
            editor.ReplaceNode(_expression, (current, _) => UnwrapCurrent(current).WithTriviaFrom(current));
        }
        else if (IsLastStatementOfBody(_statement!))
        {
            editor.RemoveNode(_statement!);
        }
        else
        {
            editor.ReplaceNode(_statement!, (current, _) => SyntaxFactory.ReturnStatement().WithTriviaFrom(current));
        }
    }

    // The edit sees the expression after earlier edits (the blocking call may sit inside the wrapped value), so the
    // value is read from the current node, not from the original one.
    private static ExpressionSyntax UnwrapCurrent(SyntaxNode current) => current switch
    {
        InvocationExpressionSyntax invocation => invocation.ArgumentList.Arguments[0].Expression,
        BaseObjectCreationExpressionSyntax creation => creation.ArgumentList!.Arguments[0].Expression,
        _ => (ExpressionSyntax)current,
    };

    private static bool IsLastStatementOfBody(ReturnStatementSyntax statement) =>
        statement.Parent is BlockSyntax { Parent: MethodDeclarationSyntax or LocalFunctionStatementSyntax } block && block.Statements.Last() == statement;

    private static bool TryGetWrappedValue(ExpressionSyntax expression, SemanticModel model, CancellationToken ct, out ExpressionSyntax value)
    {
        value = expression;
        switch (expression)
        {
            case InvocationExpressionSyntax { ArgumentList.Arguments.Count: 1 } invocation
                when model.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol { Name: "FromResult", IsStatic: true } method && TaskShapes.IsTaskClass(method.ContainingType):
                value = invocation.ArgumentList.Arguments[0].Expression;
                return true;

            case BaseObjectCreationExpressionSyntax { ArgumentList.Arguments.Count: 1 } creation
                when model.GetSymbolInfo(creation, ct).Symbol is IMethodSymbol { MethodKind: MethodKind.Constructor, Parameters.Length: 1 } constructor
                    && IsValueTaskOfResultConstructor(constructor):
                value = creation.ArgumentList.Arguments[0].Expression;
                return true;

            default:
                return false;
        }
    }

    // ValueTask<T> also has constructors that take a Task<T> or a value-task source; only the one that takes the result is a wrapper.
    private static bool IsValueTaskOfResultConstructor(IMethodSymbol constructor) =>
        constructor.ContainingType is { Name: "ValueTask", Arity: 1 } type
        && SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type, type.TypeArguments[0]);

    private static bool IsCompletedTask(ExpressionSyntax expression, TaskShape shape, SemanticModel model, CancellationToken ct) =>
        expression.IsKind(SyntaxKind.DefaultLiteralExpression)
            ? shape == TaskShape.ValueTask
            : model.GetSymbolInfo(expression, ct).Symbol is IPropertySymbol { Name: "CompletedTask", IsStatic: true } property && TaskShapes.IsTaskClass(property.ContainingType);
}
