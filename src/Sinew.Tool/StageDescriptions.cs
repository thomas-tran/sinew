using Sinew.Infrastructure;

namespace Sinew.Tool;

/// <summary>What each pipeline stage does, in the words of the dispatcher design. Only stages the generator can write appear here.</summary>
internal static class StageDescriptions
{
    public static (string Label, string Meaning) Describe(string stage, RouteDescriptor route)
    {
        var colon = stage.IndexOf(':');
        var kind = colon < 0 ? stage : stage.Substring(0, colon);
        var type = colon < 0 ? string.Empty : stage.Substring(colon + 1);
        var label = type.Length == 0 ? kind : $"{kind} {type}";

        var meaning = kind switch
        {
            "Telemetry" => "starts the dispatch activity and records metrics",
            "Admission" => "rejects the dispatch when the nesting limit is reached or the deadline of the caller has passed",
            "Access" => route.Access == AccessLevel.Protected
                ? "requires a caller of an allowed kind, then evaluates the policy when there is one; fails closed"
                : "requires an established caller; no kind or policy check",
            "Validator" => "validates the message; a failure stops the dispatch before any behavior or handler",
            "ResourceAuthorizer" => "decides whether the caller may use the resource the message names",
            "Behavior" => "wraps every stage after it, in the order listed",
            "Before" => "runs before the handler; may stop the dispatch",
            "Handler" => route.Kind == RouteKind.Event ? "receives the event" : "handles the message",
            "After" => "runs after the handler returns a result",
            "Finally" => "runs when the handler ends, however it ends",
            _ => string.Empty,
        };
        return (label, meaning);
    }
}
