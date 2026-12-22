using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Sinew.Generators;

/// <summary>Decides which behaviors wrap a message's route and in what order.</summary>
internal static class BehaviorMatcher
{
    public static ImmutableArray<ImplRef> Resolve(MessageFact message, AssemblyFacts assembly, List<Diagnostic> diagnostics)
    {
        var chosen = new List<(int Order, ImplRef Closed)>();

        foreach (var use in message.Uses)
        {
            if (!use.Behavior.IsValid)
            {
                diagnostics.Add(Diagnostic.Create(Diagnostics.InvalidBehavior, use.Location?.ToLocation(), use.Behavior.Name));
            }
            else if (!Satisfies(use.Behavior, message))
            {
                diagnostics.Add(Diagnostic.Create(
                    Diagnostics.UnsatisfiedBehavior, use.Location?.ToLocation(), use.Behavior.Name, RoutePlanner.Short(message.Fqn)));
            }
            else
            {
                chosen.Add((use.Order, Close(use.Behavior, message)));
            }
        }

        // Assembly-wide behaviors are conventions: one that does not fit a message is skipped, not an error.
        foreach (var apply in assembly.Behaviors.Where(b => b.Behavior.IsValid && InNamespace(message, b.Namespace) && Satisfies(b.Behavior, message)))
        {
            chosen.Add((apply.Order, Close(apply.Behavior, message)));
        }

        return [.. chosen
            .Distinct()
            .OrderBy(c => c.Order)
            .ThenBy(c => c.Closed.Type, StringComparer.Ordinal)
            .Select(c => c.Closed)];
    }

    /// <summary>Reports an assembly-wide behavior whose namespace filter leaves it only events, which have no behaviors.</summary>
    /// <param name="messages">Every message this project declares or handles.</param>
    public static IEnumerable<Diagnostic> ReportOverEventsOnly(AssemblyFacts assembly, IReadOnlyList<MessageFact> messages) =>
        assembly.Behaviors
            .Where(b => b.Behavior.IsValid && NamespacePrefix(b.Namespace).Length > 0 && MatchesOnlyEvents(b, messages))
            .Select(b => Diagnostic.Create(Diagnostics.BehaviorOverEventsOnly, b.Location?.ToLocation(), b.Behavior.Name, NamespacePrefix(b.Namespace)));

    // The constraints decide only when the namespace holds other messages too: over events alone the behavior never runs whatever they say.
    private static bool MatchesOnlyEvents(ApplyBehaviorFact apply, IReadOnlyList<MessageFact> messages)
    {
        var inNamespace = messages.Where(m => InNamespace(m, apply.Namespace)).ToList();
        var events = inNamespace.Where(m => m.Kind == MessageKind.Event).ToList();
        var routed = inNamespace.Where(m => m.Kind != MessageKind.Event).ToList();
        return events.Count > 0
            && (routed.Count == 0 || (!routed.Any(m => Satisfies(apply.Behavior, m)) && events.Any(m => SatisfiesConstraints(apply.Behavior, m))));
    }

    private static ImplRef Close(BehaviorFact behavior, MessageFact message) =>
        new(Fill(behavior.OpenTypeFormat, message), behavior.ExplicitContractFormat is { } contract ? Fill(contract, message) : null);

    private static string Fill(string format, MessageFact message) =>
        format.Replace("{0}", message.Fqn).Replace("{1}", message.ResultFqn);

    private static bool InNamespace(MessageFact message, string pattern)
    {
        var prefix = NamespacePrefix(pattern);
        return prefix.Length == 0
            || message.Namespace == prefix
            || message.Namespace.StartsWith(prefix + ".", StringComparison.Ordinal);
    }

    private static string NamespacePrefix(string pattern) => pattern.TrimEnd('*').TrimEnd('.');

    private static bool Satisfies(BehaviorFact behavior, MessageFact message) =>
        behavior.IsStream == (message.Kind == MessageKind.StreamQuery) && SatisfiesConstraints(behavior, message);

    private static bool SatisfiesConstraints(BehaviorFact behavior, MessageFact message)
    {
        var message0 = behavior.Constraints[0];
        var result1 = behavior.Constraints[1];

        return message0.AreTraitsSatisfiedBy(message.Traits)
            && result1.AreTraitsSatisfiedBy(message.ResultTraits)
            && message0.TypeTemplates
                .Select(template => Fill(template, message))
                .All(required => required == message.Fqn || message.Ancestors.Contains(required))
            && result1.TypeTemplates
                .Select(template => Fill(template, message))
                .All(required => required == message.ResultFqn || message.ResultAncestors.Contains(required));
    }
}
