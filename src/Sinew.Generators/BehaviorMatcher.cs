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

    private static ImplRef Close(BehaviorFact behavior, MessageFact message) =>
        new(Fill(behavior.OpenTypeFormat, message), behavior.ExplicitContractFormat is { } contract ? Fill(contract, message) : null);

    private static string Fill(string format, MessageFact message) =>
        format.Replace("{0}", message.Fqn).Replace("{1}", message.ResultFqn);

    private static bool InNamespace(MessageFact message, string pattern)
    {
        var prefix = pattern.TrimEnd('*').TrimEnd('.');
        return prefix.Length == 0
            || message.Namespace == prefix
            || message.Namespace.StartsWith(prefix + ".", StringComparison.Ordinal);
    }

    private static bool Satisfies(BehaviorFact behavior, MessageFact message)
    {
        var message0 = behavior.Constraints[0];
        var result1 = behavior.Constraints[1];

        return behavior.IsStream == (message.Kind == MessageKind.StreamQuery)
            && SatisfiesKind(message0, message.IsValueType, message.HasDefaultConstructor)
            && SatisfiesKind(result1, message.ResultIsValueType, message.ResultHasDefaultConstructor)
            && message0.TypeTemplates
                .Select(template => Fill(template, message))
                .All(required => required == message.Fqn || message.Ancestors.Contains(required))
            && result1.TypeTemplates
                .Select(template => Fill(template, message))
                .All(required => required == message.ResultFqn || message.ResultAncestors.Contains(required));
    }

    internal static bool SatisfiesKind(ConstraintFact constraint, bool isValueType, bool hasDefaultConstructor) =>
        !(constraint.RequiresClass && isValueType)
        && !(constraint.RequiresStruct && !isValueType)
        && !(constraint.RequiresNew && !hasDefaultConstructor);
}
