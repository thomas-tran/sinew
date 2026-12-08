using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests;

/// <summary>
/// Threat model F3: the envelope parser had no size limit of its own, so only the transport bounded what a hostile sender could make
/// the receiver copy and hold. The limits apply to received broker headers. Each case checks just under, at and over a limit, and
/// that the refusal never repeats the value, which may be hostile or secret.
/// </summary>
public class EnvelopeLimitsTests
{
    private static readonly EnvelopeLimits Small = new() { MaxHeaderCount = 30, MaxHeaderNameLength = 20, MaxHeaderValueLength = 50 };

    private static Dictionary<string, string> Valid() => new(CloudEventsHeaders.Write(Samples.MinimalHeader()));

    private static Dictionary<string, string> WithFiller(int total, int valueLength = 1)
    {
        var headers = Valid();
        for (var i = 0; headers.Count < total; i++)
        {
            headers["x-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new string('v', valueLength);
        }

        return headers;
    }

    [Fact]
    public void Default_limits_are_the_documented_ones()
    {
        Assert.Equal(256, EnvelopeLimits.Default.MaxHeaderCount);
        Assert.Equal(256, EnvelopeLimits.Default.MaxHeaderNameLength);
        Assert.Equal(8192, EnvelopeLimits.Default.MaxHeaderValueLength);
    }

    [Fact]
    public void Header_count_at_the_limit_is_accepted()
    {
        Assert.True(CloudEventsHeaders.TryRead(WithFiller(Small.MaxHeaderCount), Small, out _, out var error), error);
    }

    [Fact]
    public void Header_count_over_the_limit_is_refused_with_the_count_and_the_limit()
    {
        var ok = CloudEventsHeaders.TryRead(WithFiller(Small.MaxHeaderCount + 1), Small, out var header, out var error);

        Assert.False(ok);
        Assert.Null(header);
        Assert.Contains("31", error, StringComparison.Ordinal);
        Assert.Contains("30", error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_header_value_at_the_limit_is_accepted_and_one_over_is_refused()
    {
        var at = Valid();
        at["x-note"] = new string('a', Small.MaxHeaderValueLength);
        var over = Valid();
        over["x-note"] = new string('a', Small.MaxHeaderValueLength + 1);

        Assert.True(CloudEventsHeaders.TryRead(at, Small, out _, out var atError), atError);
        Assert.False(CloudEventsHeaders.TryRead(over, Small, out _, out var overError));
        Assert.Contains("51", overError, StringComparison.Ordinal);
        Assert.DoesNotContain("aaaa", overError, StringComparison.Ordinal);
    }

    [Fact]
    public void An_envelope_attribute_value_over_the_limit_is_refused()
    {
        var headers = Valid();
        headers["ce_subject"] = new string('s', Small.MaxHeaderValueLength + 1);

        var ok = CloudEventsHeaders.TryRead(headers, Small, out _, out var error);

        Assert.False(ok);
        Assert.DoesNotContain("ssss", error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_header_name_at_the_limit_is_accepted_and_one_over_is_refused()
    {
        var at = Valid();
        at[new string('n', Small.MaxHeaderNameLength)] = "v";
        var over = Valid();
        over[new string('n', Small.MaxHeaderNameLength + 1)] = "v";

        Assert.True(CloudEventsHeaders.TryRead(at, Small, out _, out var atError), atError);
        Assert.False(CloudEventsHeaders.TryRead(over, Small, out _, out var overError));
        Assert.DoesNotContain("nnnn", overError, StringComparison.Ordinal);
    }

    [Fact]
    public void The_default_overload_applies_the_default_limits()
    {
        var headers = Valid();
        headers["x-note"] = new string('a', EnvelopeLimits.Default.MaxHeaderValueLength + 1);

        Assert.False(CloudEventsHeaders.TryRead(headers, out _, out _));
    }

    [Fact]
    public void A_hostile_message_with_a_million_headers_is_refused_without_building_a_header()
    {
        var headers = new Dictionary<string, string>(1_000_000);
        for (var i = 0; i < 1_000_000; i++)
        {
            headers["x-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = "v";
        }

        var ok = CloudEventsHeaders.TryRead(headers, out var header, out var error);

        Assert.False(ok);
        Assert.Null(header);
        Assert.Contains("1000000", error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_hostile_message_with_one_ten_megabyte_value_is_refused_without_repeating_it()
    {
        var headers = Valid();
        headers["x-blob"] = new string('z', 10 * 1024 * 1024);

        var ok = CloudEventsHeaders.TryRead(headers, out _, out var error);

        Assert.False(ok);
        Assert.NotNull(error);
        Assert.True(error.Length < 300, "The refusal must not carry the value.");
    }

    [Fact]
    public void The_cloudevents_wire_profile_with_custom_limits_refuses_what_the_default_accepts()
    {
        var headers = Valid();
        headers["x-note"] = new string('a', 100);
        var envelope = Envelope(headers);

        Assert.True(CloudEventsWireProfile.Instance.TryRead(envelope, out _, out var defaultError), defaultError);
        Assert.False(CloudEventsWireProfile.Create(Small).TryRead(envelope, out _, out _));
    }

    [Fact]
    public void Limits_must_be_positive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new EnvelopeLimits { MaxHeaderCount = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new EnvelopeLimits { MaxHeaderNameLength = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new EnvelopeLimits { MaxHeaderValueLength = -1 });
    }

    private static IncomingEnvelope Envelope(Dictionary<string, string> headers) => new()
    {
        Headers = headers,
        Payload = ReadOnlyMemory<byte>.Empty,
        Received = new NoSettlement(),
    };

    private sealed class NoSettlement : IReceivedMessage
    {
        public ValueTask CompleteAsync(System.Threading.CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, System.Threading.CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, System.Threading.CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(System.Threading.CancellationToken ct) => default;
    }
}
