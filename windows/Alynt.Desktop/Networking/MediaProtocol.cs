using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Alynt.Desktop.Networking;

public enum MediaMessageKind : byte
{
    Unknown = 0,
    Hello = 1,
    Accept = 2,
    Reject = 3,
    ScreenJpeg = 10,
    SpeakerConfig = 20,
    SpeakerPcm = 21,
    SpeakerRepair = 22,
    MicrophoneConfig = 30,
    MicrophonePcm = 31,
    CameraConfig = 40,
    CameraJpeg = 41,
    CameraAvc = 42,
    ScreenAvc = 11,
    ScreenSync = 12,
    CameraSync = 43,
    CameraRepair = 44,
}

public readonly record struct MediaFrame(
    MediaMessageKind Kind,
    ReadOnlyMemory<byte> Payload,
    int Sequence = 0,
    long TimestampMicros = 0,
    ushort Flags = 0)
{
    public static MediaFrame Text(MediaMessageKind kind, string payload, int sequence = 0) =>
        new(kind, Encoding.UTF8.GetBytes(payload), sequence);
}

public readonly record struct MediaFragment(
    MediaMessageKind Kind,
    int Sequence,
    long TimestampMicros,
    int TotalPayloadBytes,
    int Index,
    int Count,
    ReadOnlyMemory<byte> Payload,
    ushort Flags = 0);

public static class MediaProtocol
{
    public const int DefaultPort = 45_822;
    public const int MaximumPayloadBytes = 12 * 1024 * 1024;
    public const int MaximumDatagramBytes = HeaderSize + MaximumFragmentPayloadBytes;
    private const int HeaderSize = 28;
    private const int MaximumFragmentPayloadBytes = 1_200;
    private const byte Version = 2;
    private static ReadOnlySpan<byte> Magic => "ALYM"u8;

    public static IReadOnlyList<byte[]> Encode(MediaFrame frame)
    {
        if (frame.Payload.Length > MaximumPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Media payload exceeds 12 MiB.");
        }

        var fragmentCount = Math.Max(
            1,
            (frame.Payload.Length + MaximumFragmentPayloadBytes - 1) / MaximumFragmentPayloadBytes);
        if (fragmentCount > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Media frame needs too many UDP fragments.");
        }

        var packets = new List<byte[]>(fragmentCount);
        for (var index = 0; index < fragmentCount; index++)
        {
            var offset = index * MaximumFragmentPayloadBytes;
            var fragmentLength = Math.Max(
                0,
                Math.Min(MaximumFragmentPayloadBytes, frame.Payload.Length - offset));
            var packet = new byte[HeaderSize + fragmentLength];
            Magic.CopyTo(packet);
            packet[4] = Version;
            packet[5] = (byte)frame.Kind;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2), frame.Flags);
            BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8, 4), frame.Sequence);
            BinaryPrimitives.WriteInt64BigEndian(packet.AsSpan(12, 8), frame.TimestampMicros);
            BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(20, 4), frame.Payload.Length);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24, 2), checked((ushort)index));
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26, 2), checked((ushort)fragmentCount));
            if (fragmentLength > 0)
            {
                frame.Payload.Span.Slice(offset, fragmentLength).CopyTo(packet.AsSpan(HeaderSize));
            }
            packets.Add(packet);
        }
        return packets;
    }

    public static bool TryDecode(ReadOnlySpan<byte> datagram, out MediaFragment fragment)
    {
        fragment = default;
        if (datagram.Length is < HeaderSize or > MaximumDatagramBytes ||
            !datagram[..4].SequenceEqual(Magic) || datagram[4] != Version)
        {
            return false;
        }

        var kind = Enum.IsDefined(typeof(MediaMessageKind), datagram[5])
            ? (MediaMessageKind)datagram[5]
            : MediaMessageKind.Unknown;
        var sequence = BinaryPrimitives.ReadInt32BigEndian(datagram.Slice(8, 4));
        var timestampMicros = BinaryPrimitives.ReadInt64BigEndian(datagram.Slice(12, 8));
        var totalPayloadBytes = BinaryPrimitives.ReadInt32BigEndian(datagram.Slice(20, 4));
        var index = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(24, 2));
        var count = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(26, 2));
        var fragmentPayloadBytes = datagram.Length - HeaderSize;
        if (totalPayloadBytes is < 0 or > MaximumPayloadBytes || count == 0 || index >= count ||
            fragmentPayloadBytes > MaximumFragmentPayloadBytes)
        {
            return false;
        }
        var expectedCount = Math.Max(
            1,
            (totalPayloadBytes + MaximumFragmentPayloadBytes - 1) / MaximumFragmentPayloadBytes);
        if (count != expectedCount || fragmentPayloadBytes != Math.Min(MaximumFragmentPayloadBytes, totalPayloadBytes - index * MaximumFragmentPayloadBytes))
        {
            return false;
        }

        fragment = new MediaFragment(
            kind,
            sequence,
            timestampMicros,
            totalPayloadBytes,
            index,
            count,
            datagram[HeaderSize..].ToArray(),
            BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(6, 2)));
        return true;
    }
}

public sealed class MediaFrameAssembler
{
    private readonly Dictionary<(MediaMessageKind Kind, int Sequence), PendingFrame> _pending = [];
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromMilliseconds(120);
    private const int MaximumPendingFrames = 6;
    private int? _lastKey;
    public long RecoveredFragments { get; private set; }

    public long DroppedFrames { get; private set; }
    public long DuplicateFragments { get; private set; }

    public bool TryAccept(MediaFragment fragment, out MediaFrame frame)
    {
        frame = default;
        if (fragment.Kind == MediaMessageKind.CameraRepair)
            return Repair(fragment, out frame);
        if (fragment.Kind == MediaMessageKind.CameraAvc && fragment.Sequence == _lastKey) return false;
        if (fragment.Count == 1)
        {
            frame = new MediaFrame(fragment.Kind, fragment.Payload, fragment.Sequence, fragment.TimestampMicros, fragment.Flags);
            return true;
        }
        if (fragment.Index == 0) Prune();
        var key = (fragment.Kind, fragment.Sequence);
        if (!_pending.TryGetValue(key, out var pending))
        {
            while (_pending.Count >= MaximumPendingFrames)
            {
                using var iterator = _pending.GetEnumerator();
                if (!iterator.MoveNext()) break;
                _pending.Remove(iterator.Current.Key);
                DroppedFrames++;
            }
            pending = new PendingFrame(fragment);
            _pending.Add(key, pending);
        }

        if (pending.TotalPayloadBytes != fragment.TotalPayloadBytes ||
            pending.Seen.Length != fragment.Count)
        {
            _pending.Remove(key);
            return false;
        }
        if (!pending.Seen[fragment.Index])
        {
            fragment.Payload.Span.CopyTo(pending.Data.AsSpan(fragment.Index * 1200));
            pending.Seen[fragment.Index] = true;
            pending.ReceivedBytes += fragment.Payload.Length;
            pending.ReceivedCount++;
            if (pending.Repairs?.ContainsKey(fragment.Index / 8) == true)
                Recover(pending, fragment.Index / 8);
        }
        else
        {
            DuplicateFragments++;
        }
        return Finish(key, pending, out frame);
    }

    private bool Repair(MediaFragment parity, out MediaFrame frame)
    {
        frame = default;
        var key = (MediaMessageKind.CameraAvc, parity.Sequence);
        if (parity.Count != 1 || parity.Payload.Length != 1200 || (parity.Flags & 8) == 0 ||
            !_pending.TryGetValue(key, out var pending) || pending.Flags != parity.Flags ||
            (parity.TimestampMicros >> 16) != pending.TotalPayloadBytes) return false;
        int group = (int)(parity.TimestampMicros & 65535);
        if (group * 8 >= pending.Seen.Length) return false;
        pending.Repairs ??= new();
        pending.Repairs[group] = parity.Payload;
        Recover(pending, group);
        return Finish(key, pending, out frame);
    }

    private void Recover(PendingFrame p, int group)
    {
        var start = group * 8;
        var end = Math.Min(start + 8, p.Seen.Length);
        int missing = -1;
        for (int i = start; i < end; i++)
        {
            if (p.Seen[i]) continue;
            if (missing >= 0) return;
            missing = i;
        }
        if (!p.Repairs!.Remove(group, out var parity) || missing < 0) return;
        var offset = missing * 1200;
        var dest = p.Data.AsSpan(offset, Math.Min(1200, p.Data.Length - offset));
        parity.Span[..dest.Length].CopyTo(dest);
        for (int i = start; i < end; i++)
        {
            if (i == missing) continue;
            var n = Math.Min(dest.Length, p.Data.Length - i * 1200);
            for (int j = 0; j < n; j++) dest[j] ^= p.Data[i*1200+j];
        }
        p.Seen[missing] = true;
        p.ReceivedBytes += dest.Length;
        p.ReceivedCount++;
        RecoveredFragments++;
    }

    private bool Finish((MediaMessageKind Kind, int Sequence) key, PendingFrame pending, out MediaFrame frame)
    {
        frame = default;
        if (pending.ReceivedCount != pending.Seen.Length || pending.ReceivedBytes != pending.TotalPayloadBytes)
            return false;
        _pending.Remove(key);
        if (key.Kind == MediaMessageKind.CameraAvc && (pending.Flags & 8) != 0) _lastKey = key.Sequence;
        frame = new MediaFrame(key.Kind, pending.Data, key.Sequence, pending.TimestampMicros, pending.Flags);
        return true;
    }

    public void Reset() { _pending.Clear(); _lastKey = null; }

    private void Prune()
    {
        var cutoff = DateTime.UtcNow - FrameTimeout;
        foreach (var key in new List<(MediaMessageKind Kind, int Sequence)>(_pending.Keys))
        {
            if (_pending[key].CreatedUtc < cutoff)
            {
                _pending.Remove(key);
                DroppedFrames++;
            }
        }
    }

    private sealed class PendingFrame(MediaFragment first)
    {
        public DateTime CreatedUtc { get; } = DateTime.UtcNow;
        public long TimestampMicros { get; } = first.TimestampMicros;
        public ushort Flags { get; } = first.Flags;
        public int TotalPayloadBytes { get; } = first.TotalPayloadBytes;
        public Dictionary<int, ReadOnlyMemory<byte>>? Repairs;
        public bool[] Seen { get; } = new bool[first.Count];
        public byte[] Data { get; } = new byte[first.TotalPayloadBytes];
        public int ReceivedBytes { get; set; }
        public int ReceivedCount { get; set; }
    }
}
