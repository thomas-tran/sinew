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

/// <summary>Adds <c>[Encrypted]</c> to a message reported by SNW0601.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(AddEncryptedAttributeCodeFixProvider)), Shared]
public sealed class AddEncryptedAttributeCodeFixProvider : CodeFixProvider
{
    private const string Title = "Add [Encrypted]";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } = [PersonalDataWithoutEncryptionAnalyzer.DiagnosticId];

    public override FixAllProvider? GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var document = context.Document;
        var root = await document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        var declaration = root?.FindToken(context.Span.Start).Parent?.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        if (declaration is null || model?.Compilation.GetTypeByMetadataName("Sinew.EncryptedAttribute") is not { } encrypted)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(Title, ct => AddAsync(document, declaration, encrypted, ct), equivalenceKey: Title),
            context.Diagnostics);
    }

    private static async Task<Document> AddAsync(Document document, TypeDeclarationSyntax message, INamedTypeSymbol encrypted, CancellationToken ct)
    {
        var editor = await DocumentEditor.CreateAsync(document, ct).ConfigureAwait(false);
        var attribute = editor.Generator.Attribute(editor.Generator.TypeExpression(encrypted)).WithAdditionalAnnotations(Formatter.Annotation);
        editor.AddAttribute(message, attribute);

        var changed = await Simplifier.ReduceAsync(editor.GetChangedDocument(), cancellationToken: ct).ConfigureAwait(false);
        return await Formatter.FormatAsync(changed, Formatter.Annotation, cancellationToken: ct).ConfigureAwait(false);
    }
}
