using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Alynt.Desktop.Networking;

public static class ClipboardTransfer
{
    private const int ChunkBytes = 32 * 1024;

    public static IEnumerable<ProtocolFrame> CreateFrames(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var bytes = Encoding.UTF8.GetBytes(text);
        var transferId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));

        yield return new ProtocolFrame(
            MessageKind.ClipboardBegin,
            $"id={transferId};bytes={bytes.LongLength};sha256={hash}");

        var chunkCount = 0;
        for (var offset = 0; offset < bytes.Length; offset += ChunkBytes)
        {
            var count = Math.Min(ChunkBytes, bytes.Length - offset);
            yield return new ProtocolFrame(
                MessageKind.ClipboardChunk,
                $"id={transferId};index={chunkCount};data={Convert.ToBase64String(bytes, offset, count)}");
            chunkCount++;
        }

        yield return new ProtocolFrame(
            MessageKind.ClipboardEnd,
            $"id={transferId};chunks={chunkCount}");
    }
}

public sealed class ClipboardTransferAssembler : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly object _gate = new();
    private MemoryStream? _buffer;
    private string? _transferId;
    private string? _expectedHash;
    private long _expectedBytes;
    private int _nextChunk;

    public bool TryAccept(ProtocolFrame frame, out string text)
    {
        lock (_gate)
        {
            text = string.Empty;
            return frame.Kind switch
            {
                MessageKind.ClipboardBegin => Begin(frame.Payload),
                MessageKind.ClipboardChunk => Append(frame.Payload),
                MessageKind.ClipboardEnd => Complete(frame.Payload, out text),
                _ => false,
            };
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            ResetCore();
        }
    }

    public void Dispose() => Reset();

    private bool Begin(string payload)
    {
        var fields = LanProtocol.ParseFields(payload);
        if (!fields.TryGetValue("id", out var transferId) || transferId.Length != 32 ||
            !fields.TryGetValue("bytes", out var byteText) ||
            !long.TryParse(byteText, NumberStyles.None, CultureInfo.InvariantCulture, out var expectedBytes) ||
            expectedBytes < 0 ||
            !fields.TryGetValue("sha256", out var expectedHash) || expectedHash.Length != 64)
        {
            ResetCore();
            return false;
        }

        ResetCore();
        _transferId = transferId;
        _expectedBytes = expectedBytes;
        _expectedHash = expectedHash;
        _buffer = new MemoryStream();
        return false;
    }

    private bool Append(string payload)
    {
        if (_buffer is null || _transferId is null)
        {
            return false;
        }

        var fields = LanProtocol.ParseFields(payload);
        if (!fields.TryGetValue("id", out var transferId) || transferId != _transferId ||
            !fields.TryGetValue("index", out var indexText) ||
            !int.TryParse(indexText, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
            index != _nextChunk ||
            !fields.TryGetValue("data", out var encoded))
        {
            ResetCore();
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(encoded);
            if (_buffer.Length + bytes.LongLength > _expectedBytes)
            {
                ResetCore();
                return false;
            }
            _buffer.Write(bytes);
            _nextChunk++;
        }
        catch (FormatException)
        {
            ResetCore();
        }

        return false;
    }

    private bool Complete(string payload, out string text)
    {
        text = string.Empty;
        if (_buffer is null || _transferId is null || _expectedHash is null)
        {
            return false;
        }

        var fields = LanProtocol.ParseFields(payload);
        if (!fields.TryGetValue("id", out var transferId) || transferId != _transferId ||
            !fields.TryGetValue("chunks", out var chunkText) ||
            !int.TryParse(chunkText, NumberStyles.None, CultureInfo.InvariantCulture, out var chunks) ||
            chunks != _nextChunk || _buffer.Length != _expectedBytes)
        {
            ResetCore();
            return false;
        }

        var bytes = _buffer.ToArray();
        var actualHash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(actualHash),
                Encoding.ASCII.GetBytes(_expectedHash)))
        {
            ResetCore();
            return false;
        }

        try
        {
            text = StrictUtf8.GetString(bytes);
            ResetCore();
            return true;
        }
        catch (DecoderFallbackException)
        {
            ResetCore();
            return false;
        }
    }

    private void ResetCore()
    {
        _buffer?.Dispose();
        _buffer = null;
        _transferId = null;
        _expectedHash = null;
        _expectedBytes = 0;
        _nextChunk = 0;
    }
}
