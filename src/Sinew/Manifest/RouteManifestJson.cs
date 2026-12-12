using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Sinew.Infrastructure;

namespace Sinew;

/// <summary>
/// The JSON format of the route manifest, written and read without reflection. The text is canonical: fixed key order, routes
/// sorted by ID, caller kinds sorted by name, two-space indent, <c>\n</c> line ends, one trailing newline, and no timestamp,
/// machine name or path, so the same routes always give the same bytes.
/// </summary>
internal static class RouteManifestJson
{
    public const string HandlerPrefix = "Handler:";

    public const int Version = 1;

    private const string Schema = "urn:sinew:manifest:1";

    // The encoder keeps "<", ">" and "+" readable; only characters JSON requires are escaped.
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly (string Name, CallerKinds Flag)[] CallerNames =
    [
        ("Agent", CallerKinds.Agent),
        ("Device", CallerKinds.Device),
        ("Service", CallerKinds.Service),
        ("System", CallerKinds.System),
        ("User", CallerKinds.User),
        ("Workload", CallerKinds.Workload),
    ];

    public static string Write(IReadOnlyList<RouteDescriptor> routes)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("$schema", Schema);
            writer.WriteNumber("manifestVersion", Version);
            writer.WriteStartArray("routes");
            foreach (var route in routes)
            {
                WriteRoute(writer, route);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length) + "\n";
    }

    public static IReadOnlyList<RouteDescriptor> Read(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ReadRoutes(document.RootElement);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"The manifest is not valid JSON: {ex.Message}", ex);
        }
    }

    private static void WriteRoute(Utf8JsonWriter writer, RouteDescriptor route)
    {
        writer.WriteStartObject();
        writer.WriteString("id", route.Id);
        writer.WriteString("kind", KindName(route.Kind));
        writer.WriteStartObject("access");
        writer.WriteString("level", route.Access == AccessLevel.Protected ? "protected" : "internal");
        if (route.Policy is not null)
        {
            writer.WriteString("policy", route.Policy);
        }

        writer.WriteStartArray("callers");
        foreach (var (name, flag) in CallerNames)
        {
            if (route.Callers.HasFlag(flag))
            {
                writer.WriteStringValue(name);
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteBoolean("validation", route.HasValidation);
        writer.WriteBoolean("resourceAuthorizer", route.HasResourceAuthorizer);
        writer.WriteStartArray("pipeline");
        foreach (var stage in route.Pipeline)
        {
            writer.WriteStringValue(stage);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static IReadOnlyList<RouteDescriptor> ReadRoutes(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("The manifest must be a JSON object with 'manifestVersion' and 'routes'.");
        }

        var version = Require(root, "manifestVersion", JsonValueKind.Number).GetInt32();
        if (version != Version)
        {
            throw new FormatException(
                $"The manifest has manifestVersion {version.ToString(CultureInfo.InvariantCulture)}, but this tool reads version {Version.ToString(CultureInfo.InvariantCulture)}. Regenerate it with 'sinew manifest', or update Sinew.Tool.");
        }

        return [.. Require(root, "routes", JsonValueKind.Array).EnumerateArray().Select(ReadRoute)];
    }

    private static RouteDescriptor ReadRoute(JsonElement route)
    {
        var id = Require(route, "id", JsonValueKind.String).GetString()!;
        var access = Require(route, "access", JsonValueKind.Object);
        return new RouteDescriptor(
            id,
            ParseKind(Require(route, "kind", JsonValueKind.String).GetString()!, id),
            ParseLevel(Require(access, "level", JsonValueKind.String).GetString()!, id),
            access.TryGetProperty("policy", out var policy) && policy.ValueKind != JsonValueKind.Null ? StringOf(policy, "policy", id) : null,
            ParseCallers(Require(access, "callers", JsonValueKind.Array), id),
            RequireBoolean(route, "validation"),
            RequireBoolean(route, "resourceAuthorizer"),
            [.. Require(route, "pipeline", JsonValueKind.Array).EnumerateArray().Select(stage => StringOf(stage, "pipeline", id))]);
    }

    private static string StringOf(JsonElement element, string name, string routeId) =>
        element.ValueKind == JsonValueKind.String && element.GetString() is { } value
            ? value
            : throw new FormatException($"Route '{routeId}' has a '{name}' entry that is not a string.");

    private static JsonElement Require(JsonElement parent, string name, JsonValueKind kind)
    {
        if (!parent.TryGetProperty(name, out var value))
        {
            throw new FormatException($"The manifest is missing '{name}'.");
        }

        return value.ValueKind == kind
            ? value
            : throw new FormatException($"'{name}' must be a JSON {kind.ToString().ToLowerInvariant()}.");
    }

    private static bool RequireBoolean(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value))
        {
            throw new FormatException($"The manifest is missing '{name}'.");
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new FormatException($"'{name}' must be true or false."),
        };
    }

    private static string KindName(RouteKind kind) => kind switch
    {
        RouteKind.Command => "command",
        RouteKind.Query => "query",
        RouteKind.Event => "event",
        RouteKind.Stream => "stream",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown route kind."),
    };

    private static RouteKind ParseKind(string name, string routeId) => name switch
    {
        "command" => RouteKind.Command,
        "query" => RouteKind.Query,
        "event" => RouteKind.Event,
        "stream" => RouteKind.Stream,
        _ => throw new FormatException($"Route '{routeId}' has unknown kind '{name}'. Expected command, query, event or stream."),
    };

    private static AccessLevel ParseLevel(string name, string routeId) => name switch
    {
        "internal" => AccessLevel.Internal,
        "protected" => AccessLevel.Protected,
        _ => throw new FormatException($"Route '{routeId}' has unknown access level '{name}'. Expected internal or protected."),
    };

    private static CallerKinds ParseCallers(JsonElement callers, string routeId)
    {
        var result = CallerKinds.None;
        foreach (var element in callers.EnumerateArray())
        {
            var name = StringOf(element, "callers", routeId);
            var match = CallerNames.Where(c => c.Name == name).Select(c => (CallerKinds?)c.Flag).FirstOrDefault();
            result |= match ?? throw new FormatException($"Route '{routeId}' lists unknown caller kind '{name}'.");
        }

        return result;
    }
}
