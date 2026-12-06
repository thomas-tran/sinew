using System.Collections.Generic;
using System.Linq;

namespace Sinew.Generators;

/// <summary>
/// The stages a dispatch passes through, in execution order, written once so the route descriptor and the manifest attribute
/// cannot disagree. The order mirrors <c>Route&lt;TMessage, TResult&gt;</c>: gate, validators, authorizers, behaviors, then the
/// handler with its hooks around it.
/// </summary>
internal static class PipelineStages
{
    public static IReadOnlyList<string> For(RoutePlan plan)
    {
        var stages = Gate();
        stages.AddRange(plan.Validators.Select(v => Stage("Validator", v)));
        stages.AddRange(plan.Authorizers.Select(a => Stage("ResourceAuthorizer", a)));
        stages.AddRange(plan.Behaviors.Select(b => Stage("Behavior", b)));
        stages.AddRange(plan.BeforeHooks.Select(h => Stage("Before", h)));
        stages.Add(Stage("Handler", plan.Handler));
        stages.AddRange(plan.AfterHooks.Select(h => Stage("After", h)));
        stages.AddRange(plan.FinallyHooks.Select(h => Stage("Finally", h)));
        return stages;
    }

    public static IReadOnlyList<string> For(EventPlan plan)
    {
        var stages = Gate();
        stages.AddRange(plan.Handlers.Select(h => Stage("Handler", h)));
        return stages;
    }

    private static List<string> Gate() => ["Telemetry", "Admission", "Access"];

    // A behavior is closed over the message by the generator (Timing<PlaceOrder, Receipt>); the route already says which message,
    // so the open name is what a reviewer wants to see.
    private static string Stage(string kind, ImplRef impl)
    {
        var name = Naming.RouteId(impl.Type);
        var generic = name.IndexOf('<');
        return $"{kind}:{(generic < 0 ? name : name.Substring(0, generic))}";
    }
}
