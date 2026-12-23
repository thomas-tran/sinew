using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sinew.Messaging;

/// <summary>The topology as written. Property order is the order in the file.</summary>
internal sealed record TopologyDocument(
    TopologyTransport Transport,
    IReadOnlyList<TopologySend> Sends,
    IReadOnlyList<TopologySubscription> Subscriptions,
    IReadOnlyList<TopologyAccess> Access)
{
    [JsonPropertyName("$schema")]
    [JsonPropertyOrder(-2)]
    public string Schema { get; } = "urn:sinew:topology:1";

    [JsonPropertyOrder(-1)]
    public int TopologyVersion { get; } = MessagingTopologyJson.Version;
}

internal sealed record TopologyTransport(string Name, string Ordering);

internal sealed record TopologySend(string Destination, string Contract, int Version, bool OrderingKey, bool Encrypted, bool Direct);

internal sealed record TopologySubscription(string Consumer, string Source, string Mode, bool Ordered);

internal sealed record TopologyAccess(string Identity, string Right, string Kind, string Entity);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(TopologyDocument))]
internal sealed partial class TopologyJson : JsonSerializerContext;

/// <summary>
/// The JSON format of the messaging topology, written by the application and read by the <c>sinew</c> tool. The text is canonical like
/// the route manifest: fixed key order, sorted entries, two-space indent, <c>\n</c> line ends and one trailing newline.
/// </summary>
internal static class MessagingTopologyJson
{
    public const int Version = 1;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Write(TopologyDocument document)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            JsonSerializer.Serialize(writer, document, TopologyJson.Default.TopologyDocument);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length) + "\n";
    }

    /// <exception cref="FormatException">The text is not a topology this version reads.</exception>
    public static TopologyDocument Read(string json)
    {
        try
        {
            var root = JsonElement.Parse(json);
            RequireVersion(root);
            return RequireEntries(root.Deserialize(TopologyJson.Default.TopologyDocument)!);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"The topology is not valid JSON of the expected shape: {ex.Message}", ex);
        }
    }

    private static void RequireVersion(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("topologyVersion", out var element)
            || element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt32(out var version))
        {
            throw new FormatException("The text is not a messaging topology: it has no 'topologyVersion' number. Write it with MessagingTopology.ToJson().");
        }

        if (version != Version)
        {
            throw new FormatException(
                $"The topology has topologyVersion {version.ToString(CultureInfo.InvariantCulture)}, but this version of Sinew reads version {Version.ToString(CultureInfo.InvariantCulture)}. Write it again with MessagingTopology.ToJson(), or update Sinew.Tool.");
        }
    }

    // The serializer checks null for properties, not for the elements of a list.
    private static TopologyDocument RequireEntries(TopologyDocument document)
    {
        RequireNoNull(document.Sends, "sends");
        RequireNoNull(document.Subscriptions, "subscriptions");
        RequireNoNull(document.Access, "access");
        return document;
    }

    private static void RequireNoNull(IReadOnlyList<object?> entries, string name)
    {
        if (entries.Contains(null))
        {
            throw new FormatException($"The topology has a null entry in '{name}'.");
        }
    }
}
