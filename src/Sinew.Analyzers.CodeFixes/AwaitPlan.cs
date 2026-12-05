using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;

namespace Sinew.Analyzers.CodeFixes;

/// <summary>
/// Everything needed to replace one blocking expression with an <c>await</c>, decided before any edit is made.
/// A plan exists only when the result compiles and means the same thing; otherwise there is no plan and no fix.
/// </summary>
/// <remarks>
/// The hard part is a method that is not yet <c>async</c>. Making it async changes what <c>return</c> means: a
/// returned task must become a returned value. The plan therefore accepts only the returns it can rewrite exactly
/// (<c>Task.CompletedTask</c>, <c>default</c> for a <c>ValueTask</c>, <c>FromResult(x)</c> and <c>new ValueTask&lt;T&gt;(x)</c>)
/// and refuses a method that returns any other task, because <c>return await other</c> would change when exceptions surface.
/// </remarks>
internal sealed class AwaitPlan
{
    private readonly ExpressionSyntax _blocking;
    private readonly ExpressionSyntax _awaited;
    private readonly SyntaxNode? _functionToMakeAsync;
    private readonly ImmutableArray<ReturnRewrite> _returns;

    private AwaitPlan(ExpressionSyntax blocking, ExpressionSyntax awaited, SyntaxNode? functionToMakeAsync, ImmutableArray<ReturnRewrite> returns)
    {
        _blocking = blocking;
        _awaited = awaited;
        _functionToMakeAsync = functionToMakeAsync;
        _returns = returns;
    }

    public static AwaitPlan? TryCreate(ExpressionSyntax blocking, SemanticModel model, CancellationToken ct)
    {
        if (!BlockingForm.TryGetAwaited(blocking, model, ct, out var awaited))
        {
            return null;
        }

        var function = blocking.Ancestors().FirstOrDefault(IsFunctionOrMember);
        if (function is not (MethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)
            || !AwaitIsAllowedBetween(blocking, function))
        {
            return null;
        }

        if (IsAsync(function))
        {
            return new AwaitPlan(blocking, awaited, functionToMakeAsync: null, []);
        }

        return function is MethodDeclarationSyntax or LocalFunctionStatementSyntax && TryPlanAsyncConversion(function, model, ct, out var returns)
            ? new AwaitPlan(blocking, awaited, function, returns)
            : null;
    }

    public void ApplyTo(DocumentEditor editor)
    {
        // Order matters: the editor applies edits in turn, and an edit to an outer node sees the inner edits already made.
        editor.ReplaceNode(_blocking, (_, _) => AwaitExpression());

        foreach (var rewrite in _returns)
        {
            rewrite.ApplyTo(editor);
        }

        if (_functionToMakeAsync is not null)
        {
            editor.ReplaceNode(_functionToMakeAsync, (function, _) => MakeAsync(function));
        }
    }

    private ExpressionSyntax AwaitExpression()
    {
        var awaitExpression = SyntaxFactory.AwaitExpression(
            SyntaxFactory.Token(SyntaxKind.AwaitKeyword).WithTrailingTrivia(SyntaxFactory.Space),
            _awaited.WithoutTrivia());
        ExpressionSyntax result = NeedsParentheses(_blocking) ? SyntaxFactory.ParenthesizedExpression(awaitExpression) : awaitExpression;
        return result.WithTriviaFrom(_blocking);
    }

    // await binds like a unary operator, so it needs parentheses wherever the blocking expression was an operand.
    private static bool NeedsParentheses(ExpressionSyntax expression) => expression.Parent switch
    {
        ExpressionStatementSyntax or EqualsValueClauseSyntax or ArgumentSyntax or ReturnStatementSyntax
            or ArrowExpressionClauseSyntax or ParenthesizedExpressionSyntax or InterpolationSyntax => false,
        AssignmentExpressionSyntax assignment => assignment.Right != expression,
        _ => true,
    };

    private static bool IsFunctionOrMember(SyntaxNode node) =>
        node is MethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax
            or MemberDeclarationSyntax or AccessorDeclarationSyntax;

    private static bool IsAsync(SyntaxNode function) => function switch
    {
        MethodDeclarationSyntax method => method.Modifiers.Any(SyntaxKind.AsyncKeyword),
        LocalFunctionStatementSyntax local => local.Modifiers.Any(SyntaxKind.AsyncKeyword),
        AnonymousFunctionExpressionSyntax lambda => lambda.Modifiers.Any(SyntaxKind.AsyncKeyword),
        _ => false,
    };

    /// <summary>False where the language forbids await: a lock, a query clause, a catch filter, unsafe code, or a conditional access that the task expression depends on.</summary>
    private static bool AwaitIsAllowedBetween(SyntaxNode blocking, SyntaxNode function)
    {
        foreach (var ancestor in blocking.Ancestors().TakeWhile(a => a != function))
        {
            if (ancestor is LockStatementSyntax or QueryExpressionSyntax or CatchFilterClauseSyntax or UnsafeStatementSyntax or FixedStatementSyntax
                || ancestor is ConditionalAccessExpressionSyntax access && access.WhenNotNull.Span.Contains(blocking.Span))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryPlanAsyncConversion(SyntaxNode function, SemanticModel model, CancellationToken ct, out ImmutableArray<ReturnRewrite> returns)
    {
        returns = default;
        var method = (IMethodSymbol?)model.GetDeclaredSymbol(function, ct);
        var (body, expressionBody, modifiers) = function switch
        {
            MethodDeclarationSyntax m => (m.Body, m.ExpressionBody?.Expression, m.Modifiers),
            LocalFunctionStatementSyntax l => (l.Body, l.ExpressionBody?.Expression, l.Modifiers),
            _ => default,
        };

        if (method is null
            || modifiers.Any(SyntaxKind.UnsafeKeyword)
            || method.Parameters.Any(p => p.RefKind != RefKind.None)
            || !TaskShapes.TryGet(method.ReturnType, out var shape)
            || HasRefLikeLocal(function, model, ct))
        {
            return false;
        }

        var rewrites = ImmutableArray.CreateBuilder<ReturnRewrite>();
        if (expressionBody is not null)
        {
            // An expression body has no statement to drop, so only a returned wrapper that unwraps to a value will do.
            if (!ReturnRewrite.TryCreate(expressionBody, statement: null, shape, model, ct, out var rewrite) || !rewrite.IsUnwrap)
            {
                return false;
            }

            rewrites.Add(rewrite);
        }
        else if (body is not null)
        {
            foreach (var statement in OwnReturns(body))
            {
                if (statement.Expression is not { } expression || !ReturnRewrite.TryCreate(expression, statement, shape, model, ct, out var rewrite))
                {
                    return false;
                }

                rewrites.Add(rewrite);
            }
        }
        else
        {
            return false;
        }

        returns = rewrites.ToImmutable();
        return true;
    }

    private static IEnumerable<ReturnStatementSyntax> OwnReturns(BlockSyntax body) =>
        body.DescendantNodes(node => node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).OfType<ReturnStatementSyntax>();

    // Locals of a ref struct type (Span<T>) cannot live in an async method.
    private static bool HasRefLikeLocal(SyntaxNode function, SemanticModel model, CancellationToken ct) =>
        function.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            .Any(declarator => model.GetDeclaredSymbol(declarator, ct) is ILocalSymbol { Type.IsRefLikeType: true });

    private static SyntaxNode MakeAsync(SyntaxNode function)
    {
        var async = SyntaxFactory.Token(SyntaxKind.AsyncKeyword).WithTrailingTrivia(SyntaxFactory.Space);
        return function switch
        {
            MethodDeclarationSyntax method => method
                .WithReturnType(method.ReturnType.WithoutLeadingTrivia())
                .WithModifiers(WithAsync(method.Modifiers, async, method.ReturnType.GetLeadingTrivia())),
            LocalFunctionStatementSyntax local => local
                .WithReturnType(local.ReturnType.WithoutLeadingTrivia())
                .WithModifiers(WithAsync(local.Modifiers, async, local.ReturnType.GetLeadingTrivia())),
            _ => function,
        };
    }

    // The conventional modifier order puts async last, before partial. With no modifiers, async takes over the
    // indentation that sat in front of the return type.
    private static SyntaxTokenList WithAsync(SyntaxTokenList modifiers, SyntaxToken async, SyntaxTriviaList returnTypeLeadingTrivia)
    {
        if (modifiers.Count == 0)
        {
            return SyntaxFactory.TokenList(async.WithLeadingTrivia(returnTypeLeadingTrivia));
        }

        var partial = modifiers.IndexOf(SyntaxKind.PartialKeyword);
        return modifiers.Insert(partial < 0 ? modifiers.Count : partial, async);
    }
}
