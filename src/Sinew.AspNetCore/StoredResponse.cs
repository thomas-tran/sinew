using System;
using System.Buffers.Binary;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Sinew.AspNetCore;

/// <summary>
/// The response of an idempotent request as it is kept in a receipt: version byte, status (2 bytes, big endian), content type length
/// (1 byte) and UTF-8 content type, then the body. Headers are not kept: a replay carries the content type and the status, which is
/// everything these routes set.
/// </summary>
internal static class StoredResponse
{
    private const byte Version = 1;
    private const int HeaderSize = 4;

    public static byte[] Encode(int status, string? contentType, ReadOnlySpan<byte> body)
    {
        var type = contentType is null ? [] : Encoding.UTF8.GetBytes(contentType);
        if (type.Length > byte.MaxValue)
        {
            throw new InvalidOperationException("A content type longer than 255 bytes cannot be stored in a receipt.");
        }

        var bytes = new byte[HeaderSize + type.Length + body.Length];
        bytes[0] = Version;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(1, 2), checked((ushort)status));
        bytes[3] = (byte)type.Length;
        type.CopyTo(bytes, HeaderSize);
        body.CopyTo(bytes.AsSpan(HeaderSize + type.Length));
        return bytes;
    }

    public static async Task WriteAsync(HttpResponse response, ReadOnlyMemory<byte> receipt, CancellationToken ct)
    {
        var stored = receipt.Span;
        if (stored.Length < HeaderSize || stored[0] != Version || stored.Length < HeaderSize + stored[3])
        {
            throw new InvalidOperationException("A stored idempotency receipt is not in the expected format. It was written by a different version or is corrupt.");
        }

        var typeLength = stored[3];
        response.StatusCode = BinaryPrimitives.ReadUInt16BigEndian(stored.Slice(1, 2));
        if (typeLength > 0)
        {
            response.ContentType = Encoding.UTF8.GetString(stored.Slice(HeaderSize, typeLength));
        }

        var body = receipt[(HeaderSize + typeLength)..];
        if (body.Length > 0)
        {
            response.ContentLength = body.Length;
            await response.Body.WriteAsync(body, ct).ConfigureAwait(false);
        }
    }
}
