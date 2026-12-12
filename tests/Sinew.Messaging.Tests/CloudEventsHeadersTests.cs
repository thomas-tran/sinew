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

    [Theory]
    [InlineData("ce_id")]
    [InlineData("CE_TENANT")]
    [InlineData("content-type")]
    [InlineData("Content-Type")]
    public void Write_does_not_let_a_propagated_header_replace_an_envelope_attribute(string name)
    {
        var sample = Samples.FullHeader();
        var header = sample with { Headers = new Dictionary<string, string> { [name] = "forged" } };

        var headers = CloudEventsHeaders.Write(header);

        Assert.Equal(sample.Id, headers["ce_id"]);
        Assert.Equal(sample.Tenant, headers["ce_tenant"]);
        Assert.Equal(sample.ContentType, headers["content-type"]);
        Assert.DoesNotContain("forged", headers.Values);
    }

    [Theory]
    [InlineData("ce_id")]
    [InlineData("CE_TENANT")]
    [InlineData("content-type")]
    [InlineData("Content-Type")]
    public void The_cloudevents_profile_refuses_a_propagated_header_named_like_an_envelope_attribute(string name)
    {
        var header = Samples.FullHeader() with { Headers = new Dictionary<string, string> { [name] = "forged" } };

        var problem = CloudEventsWireProfile.Instance.Validate(header, new byte[] { 1 });

        Assert.NotNull(problem);
        Assert.Contains(name, problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ce_tenant", "seller\0-42")]
    [InlineData("ce_orderingkey", "key\0")]
    [InlineData("ce_subject", "orders\u0007.au")]
    [InlineData("ce_source", "/services/\0orders")]
    [InlineData("ce_type", "orders.\0order-placed")]
    public void TryRead_refuses_a_control_character_in_a_free_text_attribute(string name, string value)
    {
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(Samples.FullHeader())) { [name] = value };
        if (name == "ce_type")
        {
            headers.Remove("ce_dataschema");
        }

        var ok = CloudEventsHeaders.TryRead(headers, out _, out var error);

        Assert.False(ok);
        Assert.DoesNotContain(value, error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryRead_refuses_a_tenant_longer_than_the_id_limit()
    {
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(Samples.FullHeader())) { ["ce_tenant"] = new string('t', EnvelopeFormat.MaxIdLength + 1) };

        var ok = CloudEventsHeaders.TryRead(headers, out _, out var error);

        Assert.False(ok);
        Assert.Contains("tenant", error, StringComparison.Ordinal);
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

    [Theory]
    [InlineData("0.3\n2026-12-10 INFO forged line")]
    [InlineData("a value far longer than anyone needs to see in a log line, repeated to be sure it is over the limit of what is shown")]
    public void TryRead_does_not_repeat_a_received_value_that_holds_a_line_break_or_is_long(string specVersion)
    {
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(Samples.MinimalHeader())) { ["ce_specversion"] = specVersion };

        Assert.False(CloudEventsHeaders.TryRead(headers, out _, out var error));
        Assert.DoesNotContain(specVersion, error, StringComparison.Ordinal);
        Assert.Contains("not shown", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryRead_shows_a_short_printable_value_so_the_operator_can_find_the_sender()
    {
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(Samples.MinimalHeader())) { ["ce_specversion"] = "0.3" };

        Assert.False(CloudEventsHeaders.TryRead(headers, out _, out var error));
        Assert.Contains("'0.3'", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryRead_when_the_format_version_is_newer_than_supported_fails()
    {
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(Samples.MinimalHeader())) { ["ce_sinewenvversion"] = "9" };

        Assert.False(CloudEventsHeaders.TryRead(headers, out _, out _));
    }
}
