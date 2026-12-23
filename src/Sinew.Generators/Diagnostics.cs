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
        "'{0}' implements a Sinew contract but generated code cannot use it, so it is ignored. It is private or protected, nested in a generic type, or a generic validator, authorizer or hook. Only handlers may be generic; the others must be public or internal and non-generic.",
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
        "'{0}' is not a behavior: use an open generic type with two type parameters that implements IBehavior<TMessage, TResult> or IStreamBehavior<TQuery, TItem>, in that order",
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

    public static readonly DiagnosticDescriptor ExtensionWithoutHandler = new(
        "SNW0016",
        "Validator, authorizer or hook has no handler in this project",
        "'{0}' is a {1} for '{2}', but this project has no handler for '{2}', so it is not registered and never runs. Put it in the project that holds the handler.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A project registers a validator, authorizer or hook only on a route it generates, and a route is generated in the project that holds the message's handler. In another project this type is ignored without an error, so a resource authorizer that is meant to protect the route never runs.");

    public static readonly DiagnosticDescriptor BehaviorOverEventsOnly = new(
        "SNW0017",
        "Behavior is applied to events only",
        "Behavior '{0}' never runs: the only messages in namespace '{1}' that it could apply to in this project are events, and an event route has no behaviors. Put the code in the event handler, or name a namespace that holds commands or queries.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "[assembly: ApplyBehavior] wraps the routes of commands, queries and stream queries. An event route runs its handlers without behaviors, so a namespace filter that matches only events applies the behavior to nothing. A behavior without a namespace filter is not reported.");

    public static readonly DiagnosticDescriptor MultipleBatchHandlers = new(
        "SNW0018",
        "Contract has more than one batch handler",
        "'{0}' has {1} batch handlers: {2}. A batch subscription calls one, so none is registered. Remove all but one, or register the one to use yourself in this project.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The generated module registers the IBatchHandler<T> of a contract. With two there is no right choice. A registration of IBatchHandler<T> for the contract that is written in this project, for example services.AddScoped<IBatchHandler<OrderPlaced>, ImportOrders>(), is used instead and turns this rule off for it.");

    public static readonly DiagnosticDescriptor SingletonWithScopedDependency = new(
        "SNW0005",
        "Singleton handler depends on a scoped service",
        "'{0}' is registered as a singleton but its constructor takes '{1}', which is scoped. A singleton cannot hold a scoped service. Make '{0}' scoped or transient, or inject IServiceScopeFactory and create a scope for each call.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Only dependencies the generator can see are checked: Sinew's own scoped services and types this module registers as scoped. Other registrations are checked by the container when scope validation is on.");

    public static readonly DiagnosticDescriptor LifetimeOnNonHandler = new(
        "SNW0006",
        "HandlerLifetime has no effect on this type",
        "'{0}' has [HandlerLifetime] but implements no handler contract, so the attribute is ignored. Validators, authorizers, hooks and behaviors are always scoped.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor TransientDisposable = new(
        "SNW0009",
        "Transient handler is disposable",
        "'{0}' is a transient handler that is disposable. The container keeps every instance until its scope ends, so a long-lived scope collects one per dispatch. Make it scoped, or move the disposable resource into a scoped or singleton service.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedOpenHandler = new(
        "SNW0007",
        "Generic handler cannot be closed",
        "Generic handler '{0}' cannot be used: {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A generic handler is closed by the generator over the closed message types written in this project. See the handlers guide for what is supported.");

    public static readonly DiagnosticDescriptor OpenHandlerNeverClosed = new(
        "SNW0008",
        "Generic handler is never used",
        "Generic handler '{0}' is never registered: no closed message type that it can handle is written in this project. Generated code closes a generic handler over closed message types that appear in this project's source, for example Create<Product>, and the type arguments must satisfy the handler's constraints.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);
}
