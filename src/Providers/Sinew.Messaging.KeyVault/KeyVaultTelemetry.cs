using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace Sinew.Messaging.KeyVault;

/// <summary>The counters of the provider, on the <c>Sinew</c> meter. Tags are fixed words, never key IDs.</summary>
internal sealed class KeyVaultTelemetry
{
    // Without a meter factory every instance would otherwise create a meter that nothing disposes.
    private static readonly Meter FallbackMeter = new("Sinew");

    private readonly Counter<long> _calls;
    private readonly Counter<long> _cacheHits;

    public KeyVaultTelemetry(IMeterFactory? meterFactory)
    {
        var meter = meterFactory?.Create("Sinew") ?? FallbackMeter;
        _calls = meter.CreateCounter<long>("sinew.keyvault.calls", "{call}", "Calls to Key Vault to wrap or unwrap a message key, by operation and outcome.");
        _cacheHits = meter.CreateCounter<long>("sinew.keyvault.cache.hits", "{hit}", "Message keys served from the unwrapped-key cache without calling Key Vault.");
    }

    public void Call(string operation, bool succeeded) =>
        _calls.Add(
            1,
            new KeyValuePair<string, object?>("sinew.keyvault.operation", operation),
            new KeyValuePair<string, object?>("sinew.keyvault.outcome", succeeded ? "success" : "failure"));

    public void CacheHit() => _cacheHits.Add(1);
}
