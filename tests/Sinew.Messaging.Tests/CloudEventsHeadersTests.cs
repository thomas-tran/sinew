using System;
using System.Collections.Generic;

namespace Sinew.Messaging.Tests;

public class CloudEventsHeadersTests
{
    [Fact]
    public void Write_uses_the_kafka_binary_mode_names()
    {
        var headers = CloudEventsHeaders.Write(Samples.FullHeader());

        Assert.Equal("0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3d", headers["ce_id"]);
        Assert.Equal("/services/orders", headers["ce_source"]);
        Assert.Equal("1.0", headers["ce_specversion"]);
        Assert.Equal("orders.order-placed", headers["ce_type"]);
        Assert.Equal("2026-12-05T10:15:30.123Z", headers["ce_time"]);
        Assert.Equal("urn:sinew:contract:orders.order-placed:1", headers["ce_dataschema"]);
        Assert.Equal("seller-42", headers["ce_tenant"]);
        Assert.Equal("application/json", headers["content-type"]);
        Assert.Equal("1", headers["ce_sinewenvversion"]);
        Assert.Equal("web", headers["x-channel"]);
    }

    [Fact]
    public void Write_then_TryRead_round_trips_every_field()
    {
        var header = Samples.FullHeader();

        var ok = CloudEventsHeaders.TryRead(CloudEventsHeaders.Write(header), out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(header, parsed);
    }

    [Fact]
    public void Write_omits_absent_optional_attributes()
    {
        var headers = CloudEventsHeaders.Write(Samples.MinimalHeader());

        Assert.DoesNotContain("ce_tenant", headers.Keys);
        Assert.DoesNotContain("ce_subject", headers.Keys);
    }

    [Fact]
    public void TryRead_when_a_required_attribute_is_missing_fails()
    {
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(Samples.MinimalHeader()));
        headers.Remove("ce_id");

        var ok = CloudEventsHeaders.TryRead(headers, out _, out var error);

        Assert.False(ok);
        Assert.Contains("id", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryRead_ignores_unknown_ce_extensions_and_broker_headers()
    {
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(Samples.MinimalHeader()))
        {
            ["ce_futureextension"] = "x",
            ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        };

        var ok = CloudEventsHeaders.TryRead(headers, out var parsed, out var error);

        Assert.True(ok, error);
        Assert.Equal(Samples.MinimalHeader(), parsed);
    }

    [Fact]
    public void TryRead_when_the_format_version_is_newer_than_supported_fails()
    {
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(Samples.MinimalHeader())) { ["ce_sinewenvversion"] = "9" };

        Assert.False(CloudEventsHeaders.TryRead(headers, out _, out _));
    }
}
