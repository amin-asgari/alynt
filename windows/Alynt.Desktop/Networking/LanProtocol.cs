using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Alynt.Desktop.Networking;

public enum MessageKind : byte
{
    Unknown = 0,
    Hello = 1,
    Accept = 2,
    Reject = 3,
    Ping = 4,
    Pong = 5,
    Feature = 6,
    Goodbye = 7,
    Permission = 8,
    PermissionRequest = 9,
    RemoteInput = 10,
    ClipboardBegin = 11,
    ClipboardChunk = 12,
    ClipboardEnd = 13,
}

public readonly record struct ProtocolFrame(MessageKind Kind, string Payload = "");

public static class LanProtocol
{
    public const int DefaultPort = 45_821;
    public const int MaximumPayloadBytes = 65_536;

    private static ReadOnlySpan<byte> Magic => "ALNT"u8;
    private const byte Version = 1;
    private const int HeaderSize = 12;

    public static async ValueTask WriteAsync(
        Stream stream,
        ProtocolFrame frame,
        CancellationToken cancellationToken = default)
    {
        var payload = Encoding.UTF8.GetBytes(frame.Payload);
        if (payload.Length > MaximumPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Payload exceeds 64 KiB.");
        }

        var header = new byte[HeaderSize];
        Magic.CopyTo(header);
        header[4] = Version;
        header[5] = (byte)frame.Kind;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8, 4), payload.Length);

        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask<ProtocolFrame> ReadAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);

        if (!header.AsSpan(0, 4).SequenceEqual(Magic))
        {
            throw new InvalidDataException("Invalid Alynt protocol magic.");
        }
        if (header[4] != Version)
        {
            throw new InvalidDataException($"Unsupported Alynt protocol version: {header[4]}.");
        }
        var kind = Enum.IsDefined(typeof(MessageKind), header[5])
            ? (MessageKind)header[5]
            : MessageKind.Unknown;

        var payloadLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8, 4));
        if (payloadLength is < 0 or > MaximumPayloadBytes)
        {
            throw new InvalidDataException($"Invalid Alynt payload length: {payloadLength}.");
        }

        if (payloadLength == 0)
        {
            return new ProtocolFrame(kind);
        }

        var payload = new byte[payloadLength];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return new ProtocolFrame(kind, Encoding.UTF8.GetString(payload));
    }

    public static IReadOnlyDictionary<string, string> ParseFields(string payload)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in payload.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = field.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }
            fields[field[..separator]] = field[(separator + 1)..];
        }
        return fields;
    }
}
