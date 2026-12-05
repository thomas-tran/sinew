using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;

namespace Sinew.Analyzers.CodeFixes;

/// <summary>
/// SNW0001 (a command or query has no handler) is reported by the source generator, which alone sees every handler.
/// This fix adds a handler class after the message, in the same file, with a body that throws.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(GenerateHandlerStubCodeFixProvider)), Shared]
public sealed class GenerateHandlerStubCodeFixProvider : CodeFixProvider
{
    private const string Title = "Generate handler stub";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ["SNW0001"];

    public override FixAllProvider? GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var document = context.Document;
        var root = await document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        var declaration = root?.FindToken(context.Span.Start).Parent?.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        if (declaration is null
            || model?.GetDeclaredSymbol(declaration, context.CancellationToken) is not INamedTypeSymbol message
            || HandlerStub.TryCreate(message, model.Compilation) is not { } stub)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(Title, ct => InsertAsync(document, declaration, stub, ct), equivalenceKey: Title),
            context.Diagnostics);
    }

    private static async Task<Document> InsertAsync(Document document, TypeDeclarationSyntax message, HandlerStub stub, CancellationToken ct)
    {
        var editor = await DocumentEditor.CreateAsync(document, ct).ConfigureAwait(false);
        editor.InsertAfter(message, stub.Declare(editor.Generator).WithAdditionalAnnotations(Formatter.Annotation));

        var changed = editor.GetChangedDocument();
        changed = await Simplifier.ReduceAsync(changed, cancellationToken: ct).ConfigureAwait(false);
        return await Formatter.FormatAsync(changed, Formatter.Annotation, cancellationToken: ct).ConfigureAwait(false);
    }
}
