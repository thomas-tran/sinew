using Microsoft.CodeAnalysis;

namespace Sinew.Generators;

internal static class Diagnostics
{
    private const string Category = "Sinew";

    public static readonly DiagnosticDescriptor NoHandler = new(
        "SNW0001",
        "Message has no handler",
        "'{0}' has no handler. Add a class implementing {1}.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A command or query needs exactly one handler whose result type matches the message exactly.");

    public static readonly DiagnosticDescriptor MultipleHandlers = new(
        "SNW0002",
        "Command or query has more than one handler",
        "'{0}' has {1} handlers: {2}. Remove all but one.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnreachableType = new(
        "SNW0003",
        "Type cannot be used by generated code",
        "'{0}' implements a Sinew contract but is private, protected or generic, so generated code cannot create it and it is ignored. Make it public or internal and non-generic.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor HandlerForNonConcreteMessage = new(
        "SNW0004",
        "Handler is for a message that is never dispatched",
        "'{0}' handles '{1}', which is abstract or an interface. A message is routed by its runtime type, so this handler would never be called. Handle each concrete message instead.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidBehavior = new(
        "SNW0011",
        "Behavior type is not valid",
        "'{0}' is not a behavior: use an open generic type with two type parameters that implements IBehavior<TMessage, TResult>",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsatisfiedBehavior = new(
        "SNW0012",
        "Behavior cannot be applied to this message",
        "Behavior '{0}' named by [Use] on '{1}' has constraints that '{1}' does not satisfy",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}
