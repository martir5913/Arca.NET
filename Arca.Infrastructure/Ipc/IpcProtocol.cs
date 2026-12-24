using System.Buffers.Binary;
using System.Text;

namespace Arca.Infrastructure.Ipc;

/// <summary>
/// Protocolo binario con prefijo de longitud (ARC2) libre de inyección de delimitadores
/// y sin límite fijo de 4 KB. Soporta valores con '|', saltos de línea, JSON y certificados.
/// </summary>
public static class IpcProtocol
{
    public static ReadOnlySpan<byte> MagicV2 => "ARC2"u8;

    public const int MagicLength = 4;
    public const int MaxFramePayloadBytes = 2 * 1024 * 1024; // 2 MB máximo por mensaje
    public const int MaxV1LineBytes = 64 * 1024;             // 64 KB máximo para comandos legacy v1
    public const int MaxFieldCount = 100_000;

    public static bool IsMagicV2(ReadOnlySpan<byte> header)
        => header.Length >= MagicLength && header[..MagicLength].SequenceEqual(MagicV2);

    public static byte[] EncodeFrame(IReadOnlyList<string?> fields)
    {
        if (fields.Count > MaxFieldCount)
            throw new InvalidOperationException($"Too many protocol fields: {fields.Count}.");

        var encodedFields = new byte[fields.Count][];
        long payloadSize = sizeof(int); // fieldCount

        for (int i = 0; i < fields.Count; i++)
        {
            payloadSize += sizeof(int); // field length
            if (fields[i] != null)
            {
                var bytes = Encoding.UTF8.GetBytes(fields[i]!);
                encodedFields[i] = bytes;
                payloadSize += bytes.Length;
            }
            else
            {
                encodedFields[i] = [];
            }
        }

        if (payloadSize > MaxFramePayloadBytes)
            throw new InvalidOperationException($"IPC frame exceeds maximum allowed size ({MaxFramePayloadBytes} bytes).");

        var buffer = new byte[MagicLength + sizeof(int) + (int)payloadSize];
        MagicV2.CopyTo(buffer.AsSpan(0, MagicLength));
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(MagicLength, sizeof(int)), (int)payloadSize);

        var offset = MagicLength + sizeof(int);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(offset, sizeof(int)), fields.Count);
        offset += sizeof(int);

        for (int i = 0; i < fields.Count; i++)
        {
            if (fields[i] == null)
            {
                BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(offset, sizeof(int)), -1);
                offset += sizeof(int);
            }
            else
            {
                var bytes = encodedFields[i];
                BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(offset, sizeof(int)), bytes.Length);
                offset += sizeof(int);
                Buffer.BlockCopy(bytes, 0, buffer, offset, bytes.Length);
                offset += bytes.Length;
            }
        }

        return buffer;
    }

    public static async Task WriteFrameAsync(Stream stream, IReadOnlyList<string?> fields, CancellationToken cancellationToken)
    {
        var frame = EncodeFrame(fields);
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string?[]> ReadFrameAfterMagicAsync(Stream stream, CancellationToken cancellationToken)
    {
        var lenBuf = new byte[sizeof(int)];
        await ReadExactlyAsync(stream, lenBuf, cancellationToken).ConfigureAwait(false);

        var payloadLength = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
        if (payloadLength < sizeof(int) || payloadLength > MaxFramePayloadBytes)
            throw new InvalidDataException($"Invalid IPC v2 payload length: {payloadLength}.");

        var payload = new byte[payloadLength];
        await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false);

        return DecodePayload(payload);
    }

    public static string?[] DecodePayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < sizeof(int))
            throw new InvalidDataException("Truncated IPC v2 payload.");

        var offset = 0;
        var fieldCount = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset, sizeof(int)));
        offset += sizeof(int);

        if (fieldCount < 0 || fieldCount > MaxFieldCount)
            throw new InvalidDataException($"Invalid IPC v2 field count: {fieldCount}.");

        var result = new string?[fieldCount];
        for (int i = 0; i < fieldCount; i++)
        {
            if (offset + sizeof(int) > payload.Length)
                throw new InvalidDataException("Truncated IPC v2 field header.");

            var fieldLen = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset, sizeof(int)));
            offset += sizeof(int);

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
                result[i] = Encoding.UTF8.GetString(payload.Slice(offset, fieldLen));
                offset += fieldLen;
            }
        }

        return result;
    }

    public static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Unexpected end of IPC stream.");

            totalRead += read;
        }
    }
}
