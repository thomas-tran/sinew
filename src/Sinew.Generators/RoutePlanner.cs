using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace Sinew.Generators;

internal sealed record RoutePlan(
    MessageFact Message,
    ImplRef Handler,
    ImmutableArray<ImplRef> Validators,
    ImmutableArray<ImplRef> Authorizers,
    ImmutableArray<ImplRef> BeforeHooks,
    ImmutableArray<ImplRef> AfterHooks,
    ImmutableArray<ImplRef> FinallyHooks,
    ImmutableArray<ImplRef> Behaviors,
    bool ResultAnnotationsDiffer)
{
    /// <summary>Every type the module registers for this route, so the registration and the lifetime checks see the same set.</summary>
    public IEnumerable<ImplRef> Registered => new[] { Handler }
        .Concat(Validators)
        .Concat(Authorizers)
        .Concat(BeforeHooks)
        .Concat(AfterHooks)
        .Concat(FinallyHooks)
        .Concat(Behaviors);
}

internal sealed record EventPlan(MessageFact Event, ImmutableArray<ImplRef> Handlers);

internal sealed record GenerationPlan(
    ImmutableArray<RoutePlan> Routes,
    ImmutableArray<EventPlan> Events,
    ImmutableArray<BatchHandlerFact> BatchHandlers,
    ImmutableArray<Diagnostic> Diagnostics,
    string ModuleName);

/// <summary>Decides which routes exist and what each one contains. Pure: facts in, plan and diagnostics out.</summary>
internal static class RoutePlanner
{
    public static GenerationPlan Plan(
        ImmutableArray<TypeFacts> types,
        AssemblyFacts assembly,
        ImmutableArray<ClosedMessageFact> closedMessages,
        ImmutableArray<string> batchRegistrations)
    {
        // Each part of a partial type that has a base list yields the same facts, and would repeat every diagnostic about the type.
        types = [.. types.Distinct()];

        var diagnostics = types
            .Where(t => !t.IsNameable)
            .Select(t => Diagnostic.Create(Diagnostics.UnreachableType, t.Location?.ToLocation(), t.Name))
            .ToList();

        // Reported here, once, rather than per route: an assembly-wide behavior that is invalid applies to no route at all.
        diagnostics.AddRange(assembly.Behaviors
            .Where(b => !b.Behavior.IsValid)
            .Select(b => Diagnostic.Create(Diagnostics.InvalidBehavior, b.Location?.ToLocation(), b.Behavior.Name)));

        var usable = types.Where(t => t.IsNameable).ToList();
        var declared = DeclaredMessages(usable);
        var closed = OpenGenericCloser.Distinct(closedMessages);
        var closedHandlers = OpenGenericCloser.Close(
            [.. usable.SelectMany(t => t.OpenHandlers)],
            closed,
            KnownEvents(declared, assembly, closed),
            diagnostics);
        var impls = Distinct(usable.SelectMany(t => t.Impls).Concat(closedHandlers), i => (i.Kind, i.ImplFqn, i.Message.Fqn, i.ResultFqn));

        diagnostics.AddRange(usable
            .Where(t => t.IgnoredLifetime is not null)
            .Select(t => Diagnostic.Create(Diagnostics.LifetimeOnNonHandler, t.IgnoredLifetime?.ToLocation(), t.Name)));

        var routes = PlanRoutes(impls, declared, closed, assembly, diagnostics);
        ReportExtensionsWithoutHandler(impls, declared, closed, diagnostics);
        var events = PlanEvents(impls, declared, assembly);
        diagnostics.AddRange(BehaviorMatcher.ReportOverEventsOnly(assembly, MessagesHere(impls, declared, closed, events)));
        var batchHandlers = BatchHandlerPlanner.Plan(usable.SelectMany(t => t.BatchHandlers), batchRegistrations, diagnostics);
        LifetimeRules.Check(impls, [.. routes], [.. events], batchHandlers, diagnostics);
        var moduleName = assembly.ModuleNameOverride is { } configured && !string.IsNullOrWhiteSpace(configured)
            ? ModuleName(configured, fromAssembly: false)
            : ModuleName(assembly.AssemblyName);
        return new GenerationPlan([.. routes], [.. events], batchHandlers, [.. diagnostics], moduleName);
    }

    private static List<(MessageFact Message, LocationInfo? Location)> DeclaredMessages(List<TypeFacts> types)
    {
        var declared = new List<(MessageFact, LocationInfo?)>();
        var seen = new HashSet<string>();
        foreach (var type in types)
        {
            if (type.DeclaredMessage is { } message && seen.Add(message.Fqn))
            {
                declared.Add((message, type.Location));
            }
        }

        return declared;
    }

    /// <summary>
    /// The identifier used in <c>Add{Name}Module</c>. From an assembly name only the last segment is used, so two assemblies
    /// that end alike (<c>A.Core</c>, <c>B.Core</c>) collide; a configured name is used whole and avoids that.
    /// </summary>
    public static string ModuleName(string name, bool fromAssembly = true)
    {
        var last = fromAssembly ? name.Substring(name.LastIndexOf('.') + 1) : name;
        var cleaned = new string(last.Where(char.IsLetterOrDigit).ToArray());
        return cleaned.Length == 0 || char.IsDigit(cleaned[0]) ? "Module" + cleaned : cleaned;
    }

    private static List<RoutePlan> PlanRoutes(
        List<ImplFact> impls,
        List<(MessageFact Message, LocationInfo? Location)> declared,
        IReadOnlyList<ClosedMessageFact> closed,
        AssemblyFacts assembly,
        List<Diagnostic> diagnostics)
    {
        var handlers = impls.Where(i => i.Kind is ImplKind.CommandHandler or ImplKind.QueryHandler or ImplKind.StreamQueryHandler).ToList();
        var plans = new List<RoutePlan>();

        foreach (var group in handlers.GroupBy(h => h.Message.Fqn).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var message = group.First().Message;
            if (!message.IsConcrete)
            {
                diagnostics.AddRange(group.Select(h => Diagnostic.Create(
                    Diagnostics.HandlerForNonConcreteMessage, h.Location?.ToLocation(), Short(h.ImplFqn), Short(message.Fqn))));
                continue;
            }

            var matching = group.Where(h => h.ResultKey == message.ResultKey).ToList();
            var before = diagnostics.Count;

            if (matching.Count == 0)
            {
                diagnostics.Add(NoHandler(message, group.First().Location));
            }
            else if (matching.Count > 1)
            {
                diagnostics.AddRange(MultipleHandlers(message, matching));
            }

            if (diagnostics.Count == before)
            {
                plans.Add(PlanRoute(message, matching[0], impls, assembly, diagnostics));
            }
        }

        var handled = new HashSet<string>(handlers.Select(h => h.Message.Fqn));
        foreach (var (declaredMessage, location) in declared.Where(d => d.Message is { Kind: not MessageKind.Event, IsConcrete: true } && !handled.Contains(d.Message.Fqn)))
        {
            diagnostics.Add(NoHandler(declaredMessage, location));
        }

        // A closed generic message written in this project is as much a declaration as a non-generic one: without any handler it is the same error.
        foreach (var message in closed.Where(c => c is { IsDeclaredHere: true, Message: { Kind: not MessageKind.Event, IsConcrete: true } } && c.Shape.IsNameable && !handled.Contains(c.Message.Fqn)))
        {
            diagnostics.Add(NoHandler(message.Message, message.Location));
        }

        return plans;
    }

    // A validator, authorizer or hook is registered on a route, and a route is made where the handler is. Written in another project, one
    // is dropped without a word, and for an authorizer that means a route that is not protected. A message declared here with no handler
    // already has SNW0001, so it is left out.
    private static void ReportExtensionsWithoutHandler(
        List<ImplFact> impls,
        List<(MessageFact Message, LocationInfo? Location)> declared,
        IReadOnlyList<ClosedMessageFact> closed,
        List<Diagnostic> diagnostics)
    {
        var handlerMessages = impls
            .Where(i => i.Kind is ImplKind.CommandHandler or ImplKind.QueryHandler or ImplKind.StreamQueryHandler)
            .Select(i => i.Message)
            .ToList();
        var declaredHere = new HashSet<string>(declared.Select(d => d.Message.Fqn).Concat(closed.Where(c => c.IsDeclaredHere).Select(c => c.Message.Fqn)));

        foreach (var impl in impls.Where(i => i.Kind is ImplKind.Validator or ImplKind.ResourceAuthorizer or ImplKind.BeforeHook or ImplKind.AfterHook or ImplKind.FinallyHook))
        {
            var fqn = impl.Message.Fqn;
            if (impl.Message.Kind == MessageKind.Event
                || declaredHere.Contains(fqn)
                || handlerMessages.Any(m => m.Fqn == fqn || m.Ancestors.Contains(fqn)))
            {
                continue;
            }

            diagnostics.Add(Diagnostic.Create(
                Diagnostics.ExtensionWithoutHandler, impl.Location?.ToLocation(), Short(impl.ImplFqn), Describe(impl.Kind), Short(fqn)));
        }
    }

    // A referenced event that no handler here receives is left out: it says nothing about what this project applies a behavior to.
    private static List<MessageFact> MessagesHere(
        List<ImplFact> impls,
        List<(MessageFact Message, LocationInfo? Location)> declared,
        IReadOnlyList<ClosedMessageFact> closed,
        List<EventPlan> events) =>
        [.. declared.Select(d => d.Message),
            .. closed.Where(c => c.IsDeclaredHere).Select(c => c.Message),
            .. impls.Where(i => LifetimeReader.IsHandler(i.Kind)).Select(i => i.Message),
            .. events.Select(e => e.Event)];

    private static string Describe(ImplKind kind) => kind switch
    {
        ImplKind.Validator => "validator",
        ImplKind.ResourceAuthorizer => "resource authorizer",
        ImplKind.BeforeHook => "before hook",
        ImplKind.AfterHook => "after hook",
        _ => "finally hook",
    };

    // Concrete events the project can see, for a handler written for a bare type parameter such as IEventHandler<T> where T : IAudited.
    private static List<MessageFact> KnownEvents(List<(MessageFact Message, LocationInfo? Location)> declared, AssemblyFacts assembly, IReadOnlyList<ClosedMessageFact> closed) =>
        declared.Select(d => d.Message)
            .Concat(assembly.ReferencedEvents)
            .Concat(closed.Select(c => c.Message))
            .Where(m => m is { Kind: MessageKind.Event, IsConcrete: true })
            .GroupBy(m => m.Fqn)
            .Select(g => g.First())
            .OrderBy(m => m.Fqn, StringComparer.Ordinal)
            .ToList();

    private static RoutePlan PlanRoute(
        MessageFact message,
        ImplFact handler,
        List<ImplFact> impls,
        AssemblyFacts assembly,
        List<Diagnostic> diagnostics)
    {
        bool Applies(ImplFact i, ImplKind kind, bool matchResult) =>
            i.Kind == kind && (i.Message.Fqn == message.Fqn || message.Ancestors.Contains(i.Message.Fqn)) && (!matchResult || i.ResultKey == message.ResultKey);

        ImmutableArray<ImplRef> For(ImplKind kind, bool matchResult = false) =>
            [.. impls
                .Where(i => Applies(i, kind, matchResult))
                .Select(Reference)
                .Distinct()
                .OrderBy(r => r.Type, StringComparer.Ordinal)];

        return new RoutePlan(
            message,
            Reference(handler),
            For(ImplKind.Validator),
            For(ImplKind.ResourceAuthorizer),
            For(ImplKind.BeforeHook),
            // A stream has no single result for an after hook to observe, so none is attached.
            message.Kind == MessageKind.StreamQuery ? [] : For(ImplKind.AfterHook, matchResult: true),
            For(ImplKind.FinallyHook),
            BehaviorMatcher.Resolve(message, assembly, diagnostics),
            ResultAnnotationsDiffer: handler.ResultFqn != message.ResultFqn
                || impls.Any(i => Applies(i, ImplKind.AfterHook, matchResult: true) && i.ResultFqn != message.ResultFqn));
    }

    private static List<EventPlan> PlanEvents(List<ImplFact> impls, List<(MessageFact Message, LocationInfo? Location)> declared, AssemblyFacts assembly)
    {
        var handlers = impls.Where(i => i.Kind == ImplKind.EventHandler).ToList();
        var events = declared.Select(d => d.Message)
            .Concat(handlers.Select(h => h.Message))
            .Concat(assembly.ReferencedEvents)
            .Where(m => m is { Kind: MessageKind.Event, IsConcrete: true })
            .GroupBy(m => m.Fqn)
            .Select(g => g.First())
            .OrderBy(m => m.Fqn, StringComparer.Ordinal);

        var plans = new List<EventPlan>();
        foreach (var evt in events)
        {
            var receivers = handlers
                .Where(h => h.Message.Fqn == evt.Fqn || evt.Ancestors.Contains(h.Message.Fqn))
                .Select(Reference)
                .Distinct()
                .OrderBy(r => r.Type, StringComparer.Ordinal)
                .ToImmutableArray();

            if (receivers.Length > 0)
            {
                plans.Add(new EventPlan(evt, receivers));
            }
        }

        return plans;
    }

    private static ImplRef Reference(ImplFact impl) => new(impl.ImplFqn, impl.ExplicitContract, impl.Lifetime.Kind);

    private static Diagnostic NoHandler(MessageFact message, LocationInfo? location)
    {
        var contract = message.Kind switch
        {
            MessageKind.Query => $"IQueryHandler<{Short(message.Fqn)}, {Short(message.ResultFqn)}>",
            MessageKind.StreamQuery => $"IStreamQueryHandler<{Short(message.Fqn)}, {Short(message.ResultFqn)}>",
            MessageKind.CommandWithoutResult => $"ICommandHandler<{Short(message.Fqn)}>",
            _ => $"ICommandHandler<{Short(message.Fqn)}, {Short(message.ResultFqn)}>",
        };
        return Diagnostic.Create(Diagnostics.NoHandler, location?.ToLocation(), Short(message.Fqn), contract);
    }

    private static IEnumerable<Diagnostic> MultipleHandlers(MessageFact message, List<ImplFact> handlers)
    {
        var names = string.Join(", ", handlers.Select(h => Short(h.ImplFqn)).OrderBy(n => n, StringComparer.Ordinal));
        return handlers.Skip(1).Select(h => Diagnostic.Create(
            Diagnostics.MultipleHandlers, h.Location?.ToLocation(), Short(message.Fqn), handlers.Count, names));
    }

    // "global::Shop.Orders.Foo<global::Shop.Bar>" becomes "Foo<Bar>": readable in a diagnostic message.
    internal static string Short(string fqn) =>
        Regex.Replace(fqn.Replace("global::", string.Empty), @"(?:\w+\.)+(?=\w)", string.Empty);

    private static List<T> Distinct<T, TKey>(IEnumerable<T> source, Func<T, TKey> key) =>
        source.GroupBy(key).Select(g => g.First()).ToList();
}
