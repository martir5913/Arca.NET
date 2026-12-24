using System.Text;

namespace Arca.SDK;

/// <summary>
/// Implementación ligera y sin dependencias externas del protocolo IPC v2 ("ARC2")
/// compatible con .NET Framework 4.8 y .NET 10+.
/// </summary>
internal static class IpcProtocolV2
{
    internal static readonly byte[] MagicBytes = { 0x41, 0x52, 0x43, 0x32 }; // "ARC2"
    internal const int MagicLength = 4;
    internal const int MaxFramePayloadBytes = 2 * 1024 * 1024; // 2 MB
    internal const int MaxFieldCount = 100_000;

    internal static bool IsMagic(byte[] buffer, int count)
        => count >= MagicLength &&
           buffer[0] == MagicBytes[0] &&
           buffer[1] == MagicBytes[1] &&
           buffer[2] == MagicBytes[2] &&
           buffer[3] == MagicBytes[3];

    internal static byte[] EncodeFrame(string?[] fields)
    {
        if (fields.Length > MaxFieldCount)
            throw new InvalidOperationException($"Too many IPC fields: {fields.Length}.");

        var encodedFields = new byte[fields.Length][];
        long payloadSize = 4; // fieldCount

        for (int i = 0; i < fields.Length; i++)
        {
            payloadSize += 4;
            if (fields[i] != null)
            {
                var bytes = Encoding.UTF8.GetBytes(fields[i]!);
                encodedFields[i] = bytes;
                payloadSize += bytes.Length;
            }
            else
            {
                encodedFields[i] = Array.Empty<byte>();
            }
        }

        if (payloadSize > MaxFramePayloadBytes)
            throw new InvalidOperationException($"IPC frame exceeds maximum size ({MaxFramePayloadBytes} bytes).");

        var frame = new byte[MagicLength + 4 + (int)payloadSize];
        Buffer.BlockCopy(MagicBytes, 0, frame, 0, MagicLength);
        WriteInt32BigEndian(frame, MagicLength, (int)payloadSize);

        var offset = MagicLength + 4;
        WriteInt32BigEndian(frame, offset, fields.Length);
        offset += 4;

        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i] == null)
            {
                WriteInt32BigEndian(frame, offset, -1);
                offset += 4;
            }
            else
            {
                var bytes = encodedFields[i];
                WriteInt32BigEndian(frame, offset, bytes.Length);
                offset += 4;
                Buffer.BlockCopy(bytes, 0, frame, offset, bytes.Length);
                offset += bytes.Length;
            }
        }

        return frame;
    }

    internal static async Task<string?[]> ReadFrameAfterMagicAsync(Stream stream, CancellationToken cancellationToken)
    {
        var lenBuf = new byte[4];
        await ReadExactlyAsync(stream, lenBuf, 0, 4, cancellationToken).ConfigureAwait(false);

        var payloadLength = ReadInt32BigEndian(lenBuf, 0);
        if (payloadLength < 4 || payloadLength > MaxFramePayloadBytes)
            throw new InvalidDataException($"Invalid IPC v2 payload length: {payloadLength}.");

        var payload = new byte[payloadLength];
        await ReadExactlyAsync(stream, payload, 0, payloadLength, cancellationToken).ConfigureAwait(false);

        return DecodePayload(payload);
    }

    internal static string?[] DecodePayload(byte[] payload)
    {
        var offset = 0;
        var fieldCount = ReadInt32BigEndian(payload, offset);
        offset += 4;

        if (fieldCount < 0 || fieldCount > MaxFieldCount)
            throw new InvalidDataException($"Invalid IPC v2 field count: {fieldCount}.");

        var result = new string?[fieldCount];
        for (int i = 0; i < fieldCount; i++)
        {
            if (offset + 4 > payload.Length)
                throw new InvalidDataException("Truncated IPC v2 field header.");

            var fieldLen = ReadInt32BigEndian(payload, offset);
            offset += 4;

            if (fieldLen == -1)
            {
                result[i] = null;
            }
            else if (fieldLen < 0 || offset + fieldLen > payload.Length)
            {
                throw new InvalidDataException($"Invalid IPC v2 field length: {fieldLen}.");
            }
            else
            {
                result[i] = Encoding.UTF8.GetString(payload, offset, fieldLen);
                offset += fieldLen;
            }
        }

        return result;
    }

    internal static async Task ReadExactlyAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        int totalRead = 0;
        while (totalRead < count)
        {
            var read = await stream.ReadAsync(buffer, offset + totalRead, count - totalRead, cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Unexpected end of IPC stream.");

            totalRead += read;
        }
    }

    private static void WriteInt32BigEndian(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)((value >> 24) & 0xFF);
        buffer[offset + 1] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 3] = (byte)(value & 0xFF);
    }

    private static int ReadInt32BigEndian(byte[] buffer, int offset)
    {
        return (buffer[offset] << 24) |
               (buffer[offset + 1] << 16) |
               (buffer[offset + 2] << 8) |
               buffer[offset + 3];
    }
}
