using System.Collections.Immutable;
using System.Composition;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;

namespace Sinew.Analyzers.CodeFixes;

/// <summary>Converts a blocking call reported by SNW0201 to <c>await</c>, making the method async when that is safe.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(AwaitInsteadOfBlockingCodeFixProvider)), Shared]
public sealed class AwaitInsteadOfBlockingCodeFixProvider : CodeFixProvider
{
    private const string Title = "Convert to await";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } = [BlockingOnAsyncAnalyzer.DiagnosticId];

    // Two fixes in one method both add "async" and rewrite the same returns, so merging them would conflict.
    public override FixAllProvider? GetFixAllProvider() => null;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var document = context.Document;
        var root = await document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (root?.FindNode(context.Span, getInnermostNodeForTie: true) is not ExpressionSyntax blocking || model is null)
        {
            return;
        }

        if (AwaitPlan.TryCreate(blocking, model, context.CancellationToken) is not { } plan)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(Title, ct => ApplyAsync(document, plan, ct), equivalenceKey: Title),
            context.Diagnostics);
    }

    private static async Task<Document> ApplyAsync(Document document, AwaitPlan plan, CancellationToken ct)
    {
        var editor = await DocumentEditor.CreateAsync(document, ct).ConfigureAwait(false);
        plan.ApplyTo(editor);
        return editor.GetChangedDocument();
    }
}
