using System;
using System.Buffers.Binary;
using System.Text;

namespace Sinew.Messaging;

/// <summary>
/// Builds the associated data that binds a ciphertext to the envelope identity. A ciphertext lifted into another message (other
/// ID, contract, tenant or key) fails authentication. Every variable-length field is length-prefixed so moving characters from
/// one field to the next cannot produce the same bytes.
/// </summary>
internal static class PayloadAad
{
    private static readonly byte[] Magic = "SNWENC1"u8.ToArray();

    public static byte[] Build(Guid messageId, ContractKey contract, string? tenant, PayloadEncryption encryption)
    {
        var writer = new Writer();
        writer.Raw(Magic);
        writer.Text(encryption.KeyId);
        writer.Text(encryption.Algorithm);
        writer.Int32(encryption.Version);
        Span<byte> id = stackalloc byte[16];
        messageId.TryWriteBytes(id, bigEndian: true, out _);
        writer.Raw(id);
        writer.Text(contract.Name);
        writer.Int32(contract.Version);
        if (tenant is null)
        {
            writer.Raw([0]);
        }
        else
        {
            writer.Raw([1]);
            writer.Text(tenant);
        }

        return writer.ToArray();
    }

    private sealed class Writer
    {
        private byte[] _buffer = new byte[128];
        private int _length;

        public void Raw(ReadOnlySpan<byte> bytes)
        {
            if (_length + bytes.Length > _buffer.Length)
            {
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + bytes.Length));
            }

            bytes.CopyTo(_buffer.AsSpan(_length));
            _length += bytes.Length;
        }

        public void Int32(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            Raw(bytes);
        }

        public void Text(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Span<byte> prefix = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(prefix, (uint)bytes.Length);
            Raw(prefix);
            Raw(bytes);
        }

        public byte[] ToArray() => _buffer.AsSpan(0, _length).ToArray();
    }
}
