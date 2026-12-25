using Newtonsoft.Json;

namespace Sinew.Store.CosmosDb.Tests;

/// <summary>A document of the application, in the partition of the store.</summary>
public sealed class Stock
{
    [JsonProperty("id")]
    public required string Id { get; init; }

    [JsonProperty("pk")]
    public required string Pk { get; init; }

    [JsonProperty("count")]
    public required int Count { get; init; }

    /// <summary>A name the store's outbox rows use too.</summary>
    [JsonProperty("sentAt")]
    public string SentAt { get; init; } = "2020-01-01T00:00:00.0000000Z";
}
