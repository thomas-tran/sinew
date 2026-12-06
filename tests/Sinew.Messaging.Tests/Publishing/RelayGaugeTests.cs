using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.Publishing;

/// <summary>Roadmap 0.7: observable gauges of the relay's own state. Backlog gauges need a store query and are not built.</summary>
public class RelayGaugeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Reads the observable instruments of one test's meters on demand.</summary>
    private sealed class GaugeReader : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string Name, double Value)> _last = [];

        public GaugeReader(TestMeterFactory meters)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, meters))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => _last.Add((instrument.Name, value)));
            _listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => _last.Add((instrument.Name, value)));
            _listener.Start();
        }

        public double[] Read(string name)
        {
            _last.Clear();
            _listener.RecordObservableInstruments();
            return _last.Where(m => m.Name == name).Select(m => m.Value).ToArray();
        }

        public void Dispose() => _listener.Dispose();
    }

    [Fact]
    public async Task Before_the_first_cycle_the_relay_holds_no_lease_and_reports_no_cycle_age()
    {
        await using var app = OutboxApp.Create(m => m.Shards = 3);
        _ = app.Relay;
        using var gauges = new GaugeReader(app.Meters);

        Assert.Equal([0d], gauges.Read("sinew.relay.leases.held"));
        Assert.Empty(gauges.Read("sinew.relay.cycle.age"));
    }

    [Fact]
    public async Task The_relay_reports_the_shard_leases_it_holds()
    {
        await using var app = OutboxApp.Create(m => m.Shards = 3);
        using var gauges = new GaugeReader(app.Meters);

        await app.Relay.RunOnceAsync(Ct);

        Assert.Equal([3d], gauges.Read("sinew.relay.leases.held"));
    }

    [Fact]
    public async Task The_relay_reports_the_seconds_since_its_last_completed_cycle()
    {
        await using var app = OutboxApp.Create();
        using var gauges = new GaugeReader(app.Meters);
        await app.Relay.RunOnceAsync(Ct);

        app.Time.Advance(TimeSpan.FromSeconds(12));

        Assert.Equal([12d], gauges.Read("sinew.relay.cycle.age"));
    }

    [Fact]
    public async Task The_relay_reports_the_shards_that_are_backing_off_after_a_failed_send()
    {
        await using var app = OutboxApp.Create();
        using var gauges = new GaugeReader(app.Meters);
        app.Transport.BeforeSend = _ => new TimeoutException();
        await app.Dispatcher.PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), Ct);

        await app.Relay.RunOnceAsync(Ct);

        Assert.Equal([1d], gauges.Read("sinew.relay.shards.backing_off"));
    }
}
