using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Sinew.Generators;

namespace Sinew.Analyzers;

/// <summary>
/// SNW0601: a message that crosses the process boundary carries a <c>[PersonalData]</c> property and is not <c>[Encrypted]</c>, so the
/// data is readable in the outbox, on the broker and in every backup of them.
/// </summary>
/// <remarks>
/// Limit: <c>encrypt: true</c> on a registration is not seen, because the contract may be registered in another project. Mark the type
/// as well: the attribute holds on every registration.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PersonalDataWithoutEncryptionAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "SNW0601";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Message with personal data is not encrypted",
        "'{0}' leaves the process with personal data in clear text: {1}. Add [Encrypted] to the message.",
        "Sinew",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A message with [Message], or an integration event, is stored in the outbox and sent through a broker. Properties marked [PersonalData], on the message or on a type it holds, can be read there unless the message is [Encrypted].");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Rule];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(Check, SymbolKind.NamedType);
    }

    private static void Check(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.IsAbstract || !LeavesTheProcess(type) || IsEncrypted(type))
        {
            return;
        }

        var personalData = PersonalDataIn(type);
        if (personalData.Count > 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(Rule, type.Locations[0], type.Name, string.Join(", ", personalData)));
        }
    }

    private static bool LeavesTheProcess(INamedTypeSymbol type) =>
        Has(type, "MessageAttribute") || type.AllInterfaces.Any(i => SymbolMatching.IsSinew(i, "IIntegrationEvent", 0));

    private static bool IsEncrypted(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (Has(current, "EncryptedAttribute"))
            {
                return true;
            }
        }

        return false;
    }

    // The payload holds the whole object graph, so a marked property of a nested type or of a list element is sent too.
    private static List<string> PersonalDataIn(INamedTypeSymbol message)
    {
        var found = new List<string>();
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var pending = new Queue<ITypeSymbol>();
        pending.Enqueue(message);
        while (pending.Count > 0)
        {
            var type = pending.Dequeue();
            if (!seen.Add(type))
            {
                continue;
            }

            if (type is IArrayTypeSymbol array)
            {
                pending.Enqueue(array.ElementType);
            }
            else if (type is INamedTypeSymbol named)
            {
                foreach (var argument in named.TypeArguments)
                {
                    pending.Enqueue(argument);
                }

                if (!IsFrameworkType(named))
                {
                    ReadProperties(named, found, pending);
                }
            }
        }

        return found;
    }

    private static void ReadProperties(INamedTypeSymbol type, List<string> found, Queue<ITypeSymbol> pending)
    {
        foreach (var property in type.GetMembers().OfType<IPropertySymbol>().Where(p => !p.IsStatic))
        {
            if (Has(property, "PersonalDataAttribute"))
            {
                found.Add($"'{type.Name}.{property.Name}'");
            }
            else
            {
                pending.Enqueue(property.Type);
            }
        }

        if (type.BaseType is { } baseType)
        {
            pending.Enqueue(baseType);
        }
    }

    private static bool IsFrameworkType(INamedTypeSymbol type)
    {
        var ns = type.ContainingNamespace;
        while (ns is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
        {
            ns = ns.ContainingNamespace;
        }

        return ns is { Name: "System" };
    }

    private static bool Has(ISymbol symbol, string attribute) =>
        symbol.GetAttributes().Any(a => SymbolMatching.IsAttribute(a, attribute));
}
