using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace Sinew.Messaging.KeyVault.Tests;

public class KeyVaultTelemetryTests
{
    [Fact]
    public void Instances_without_a_meter_factory_share_one_meter()
    {
        var meters = new HashSet<Meter>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                // A meter made by an IMeterFactory has a scope; only the fallback meter has none.
                if (instrument.Name == "sinew.keyvault.calls" && instrument.Meter.Scope is null)
                {
                    lock (meters)
                    {
                        meters.Add(instrument.Meter);
                    }
                }
            },
        };
        listener.Start();

        _ = new KeyVaultTelemetry(null);
        _ = new KeyVaultTelemetry(null);

        lock (meters)
        {
            Assert.Single(meters);
        }
    }
}
