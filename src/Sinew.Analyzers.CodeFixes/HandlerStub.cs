using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Editing;
using Sinew.Generators;

namespace Sinew.Analyzers.CodeFixes;

/// <summary>The handler class that satisfies a message: its name, the contract it implements and the method it needs.</summary>
internal sealed class HandlerStub
{
    private readonly INamedTypeSymbol _message;
    private readonly INamedTypeSymbol _contract;
    private readonly INamedTypeSymbol _returnType;
    private readonly INamedTypeSymbol _cancellationToken;
    private readonly INamedTypeSymbol _notImplemented;
    private readonly string _parameterName;

    private HandlerStub(
        INamedTypeSymbol message,
        INamedTypeSymbol contract,
        INamedTypeSymbol returnType,
        INamedTypeSymbol cancellationToken,
        INamedTypeSymbol notImplemented,
        string parameterName)
    {
        _message = message;
        _contract = contract;
        _returnType = returnType;
        _cancellationToken = cancellationToken;
        _notImplemented = notImplemented;
        _parameterName = parameterName;
    }

    /// <summary>
    /// A stub for a command or query, or <see langword="null"/> when none can be made: the type is not a message, a
    /// Sinew or framework type is missing, or the handler's name is already taken (the diagnostic is then about another type).
    /// </summary>
    public static HandlerStub? TryCreate(INamedTypeSymbol message, Compilation compilation)
    {
        if (ReadMessage(message) is not { } shape
            || IsNameTaken(message, message.Name + "Handler")
            || compilation.GetTypeByMetadataName("Sinew." + shape.HandlerMetadataName) is not { } handlerContract
            || compilation.GetTypeByMetadataName("System.Threading.CancellationToken") is not { } cancellationToken
            || compilation.GetTypeByMetadataName("System.NotImplementedException") is not { } notImplemented)
        {
            return null;
        }

        var result = shape.Result;
        var returnType = result is null
            ? compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask")
            : compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1")?.Construct(result);
        if (returnType is null)
        {
            return null;
        }

        var contract = result is null ? handlerContract.Construct(message) : handlerContract.Construct(message, result);
        return new HandlerStub(message, contract, returnType, cancellationToken, notImplemented, shape.ParameterName);
    }

    public SyntaxNode Declare(SyntaxGenerator generator)
    {
        var handle = generator.MethodDeclaration(
            "HandleAsync",
            parameters:
            [
                generator.ParameterDeclaration(_parameterName, generator.TypeExpression(_message)),
                generator.ParameterDeclaration("ct", generator.TypeExpression(_cancellationToken)),
            ],
            returnType: generator.TypeExpression(_returnType),
            accessibility: Accessibility.Public,
            statements: [generator.ThrowStatement(generator.ObjectCreationExpression(generator.TypeExpression(_notImplemented)))]);

        return generator.ClassDeclaration(
            _message.Name + "Handler",
            accessibility: _message.DeclaredAccessibility,
            modifiers: DeclarationModifiers.Sealed,
            interfaceTypes: [generator.TypeExpression(_contract)],
            members: [handle]);
    }

    // The handler contract for the message's kind, matched by name like the generator does.
    private static MessageShape? ReadMessage(INamedTypeSymbol message)
    {
        var interfaces = message.AllInterfaces;
        if (interfaces.FirstOrDefault(i => SymbolMatching.IsSinew(i, "IQuery", 1)) is { } query)
        {
            return new MessageShape("IQueryHandler`2", "query", query.TypeArguments[0]);
        }

        if (interfaces.FirstOrDefault(i => SymbolMatching.IsSinew(i, "ICommand", 1)) is { } command)
        {
            return new MessageShape("ICommandHandler`2", "command", command.TypeArguments[0]);
        }

        return interfaces.Any(i => SymbolMatching.IsSinew(i, "ICommand", 0))
            ? new MessageShape("ICommandHandler`1", "command", null)
            : null;
    }

    private readonly struct MessageShape(string handlerMetadataName, string parameterName, ITypeSymbol? result)
    {
        public string HandlerMetadataName { get; } = handlerMetadataName;

        public string ParameterName { get; } = parameterName;

        public ITypeSymbol? Result { get; } = result;
    }

    private static bool IsNameTaken(INamedTypeSymbol message, string name) =>
        message.ContainingType is { } container
            ? container.GetMembers(name).Any()
            : message.ContainingNamespace.GetMembers(name).Any();
}
