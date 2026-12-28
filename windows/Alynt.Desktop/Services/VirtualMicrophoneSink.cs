using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Alynt.Desktop.Networking;

namespace Alynt.Desktop.Services;

/// <summary>
/// Non-blocking bridge between the UDP microphone receiver and the Alynt
/// WaveRT capture driver. The kernel contract is deliberately independent of
/// the Android/network protocol so app-only updates do not require a driver
/// reinstall.
/// </summary>
public sealed class VirtualMicrophoneSink : IAsyncDisposable
{
    private const int RetryIntervalMilliseconds = 1_000;

    private readonly object _gate = new();
    private readonly Channel<byte[]> _packets = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(12)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _writerTask;

    private FileStream? _stream;
    private MicrophoneWireFormat? _format;
    private long _nextOpenAttemptTick;
    private int _sequence;
    private int _available;
    private int _disposed;

    public VirtualMicrophoneSink()
    {
        _writerTask = Task.Run(() => WriterLoopAsync(_lifetime.Token), CancellationToken.None);
    }

    public event EventHandler? AvailabilityChanged;

    public bool IsAvailable => Volatile.Read(ref _available) != 0;

    public bool Configure(string configuration)
    {
        var fields = LanProtocol.ParseFields(configuration);
        if (!fields.TryGetValue("rate", out var rateText) ||
            !int.TryParse(rateText, out var sampleRate) ||
            sampleRate is < 8_000 or > 192_000 ||
            !fields.TryGetValue("channels", out var channelText) ||
            !ushort.TryParse(channelText, out var channels) ||
            channels is < 1 or > 2 ||
            !fields.TryGetValue("format", out var sampleFormat) ||
            !string.Equals(sampleFormat, "s16", StringComparison.Ordinal))
        {
            return false;
        }

        var next = new MicrophoneWireFormat(sampleRate, channels, BitsPerSample: 16);
        lock (_gate)
        {
            if (_format == next) return true;
            _format = next;
            CloseStreamLocked();
            _nextOpenAttemptTick = 0;
        }
        return true;
    }

    public void TryWrite(ReadOnlySpan<byte> pcm)
    {
        if (Volatile.Read(ref _disposed) != 0 || pcm.IsEmpty) return;
        MicrophoneWireFormat? format;
        lock (_gate) format = _format;
        if (format is null) return;

        var packet = new byte[AlyntVirtualMicrophoneContract.HeaderBytes + pcm.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(
            packet.AsSpan(0, 4),
            AlyntVirtualMicrophoneContract.PacketMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(
            packet.AsSpan(4, 2),
            AlyntVirtualMicrophoneContract.ContractVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(
            packet.AsSpan(6, 2),
            AlyntVirtualMicrophoneContract.HeaderBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8, 4), checked((uint)format.Value.SampleRate));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(12, 2), format.Value.Channels);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(14, 2), format.Value.BitsPerSample);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16, 4), checked((uint)pcm.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(
            packet.AsSpan(20, 4),
            unchecked((uint)Interlocked.Increment(ref _sequence)));
        pcm.CopyTo(packet.AsSpan(AlyntVirtualMicrophoneContract.HeaderBytes));
        _packets.Writer.TryWrite(packet);
    }

    private async Task WriterLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var packet in _packets.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                FileStream? stream;
                lock (_gate)
                {
                    stream = _stream ?? TryOpenStreamLocked();
                }
                if (stream is null) continue;

                try
                {
                    await stream.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_stream, stream))
                        {
                            CloseStreamLocked();
                            _nextOpenAttemptTick = Environment.TickCount64 + RetryIntervalMilliseconds;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private FileStream? TryOpenStreamLocked()
    {
        var now = Environment.TickCount64;
        if (_format is null || now < _nextOpenAttemptTick) return null;
        _nextOpenAttemptTick = now + RetryIntervalMilliseconds;
        try
        {
            _stream = new FileStream(
                AlyntVirtualMicrophoneContract.DevicePath,
                FileMode.Open,
                FileAccess.Write,
                FileShare.ReadWrite,
                bufferSize: 4_096,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            SetAvailable(true);
            return _stream;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            SetAvailable(false);
            return null;
        }
    }

    private void CloseStreamLocked()
    {
        _stream?.Dispose();
        _stream = null;
        SetAvailable(false);
    }

    private void SetAvailable(bool value)
    {
        var next = value ? 1 : 0;
        if (Interlocked.Exchange(ref _available, next) != next)
        {
            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _packets.Writer.TryComplete();
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { await _writerTask.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        lock (_gate) CloseStreamLocked();
        _lifetime.Dispose();
    }

    private readonly record struct MicrophoneWireFormat(
        int SampleRate,
        ushort Channels,
        ushort BitsPerSample);
}
