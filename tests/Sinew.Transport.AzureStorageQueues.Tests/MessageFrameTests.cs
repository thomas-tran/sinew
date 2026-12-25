using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Sinew.Transport.AzureStorageQueues.Tests;

public sealed class MessageFrameTests
{
    private static readonly Dictionary<string, string> Headers = new(StringComparer.Ordinal)
    {
        ["ce_id"] = "0198f3a2-0000-7000-8000-000000000001",
        ["content-type"] = "application/json",
        ["x-note"] = "café \"quoted\" \\ and ☃",
    };

    [Fact]
    public void A_frame_round_trips_headers_and_every_payload_byte()
    {
        var payload = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

        var frame = MessageFrame.Encode(Headers, payload);
        var ok = MessageFrame.TryDecode(frame, out var headers, out var decoded, out var error);

        Assert.True(ok, error);
        Assert.Equal(Headers, headers);
        Assert.Equal(payload, decoded.ToArray());
    }

    [Fact]
    public void An_empty_payload_and_no_headers_round_trip()
    {
        var frame = MessageFrame.Encode(new Dictionary<string, string>(), []);

        Assert.True(MessageFrame.TryDecode(frame, out var headers, out var payload, out var error), error);
        Assert.Empty(headers);
        Assert.True(payload.IsEmpty);
    }

    [Fact]
    public void The_largest_frame_is_48_KiB_so_that_its_base64_form_is_64_KiB()
    {
        Assert.Equal(49152, MessageFrame.MaxFrameBytes);
        Assert.Equal(65536, (MessageFrame.MaxFrameBytes + 2) / 3 * 4);
    }

    [Fact]
    public void Bytes_that_are_not_a_frame_are_not_decoded()
    {
        Assert.False(MessageFrame.TryDecode(new byte[] { 0x7b, 0x7d }, out _, out _, out var error));
        Assert.Contains("frame", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_frame_cut_short_is_not_decoded()
    {
        var frame = MessageFrame.Encode(Headers, new byte[10]);

        Assert.False(MessageFrame.TryDecode(frame.AsMemory(0, 8), out _, out _, out _));
        Assert.False(MessageFrame.TryDecode(ReadOnlyMemory<byte>.Empty, out _, out _, out _));
    }

    [Fact]
    public void A_frame_with_headers_that_are_not_a_string_map_is_not_decoded()
    {
        var json = Encoding.UTF8.GetBytes("{\"a\":1}");
        var frame = new byte[5 + json.Length];
        frame[0] = 1;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), json.Length);
        json.CopyTo(frame, 5);

        Assert.False(MessageFrame.TryDecode(frame, out _, out _, out _));
    }

    [Theory]
    [InlineData("invalid UTF-8")]
    [InlineData("lone surrogate")]
    public void Header_text_that_is_not_valid_unicode_is_refused_not_thrown(string kind)
    {
        var frame = MessageFrame.Encode(new Dictionary<string, string> { ["a"] = "QQQQQQ" }, new byte[1]);
        var at = frame.AsSpan().IndexOf("QQQQQQ"u8);
        ReadOnlySpan<byte> bad = kind == "invalid UTF-8" ? [0xFF] : @"\ud800"u8;
        bad.CopyTo(frame.AsSpan(at));

        Assert.False(MessageFrame.TryDecode(frame, out _, out _, out var error));
        Assert.NotEmpty(error);
    }
}
