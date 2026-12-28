using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.CoreAudioApi;

namespace Alynt.Desktop.Services;

public sealed class SpeakerCaptureService : IAsyncDisposable
{
    private static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid FloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");
    private readonly object _gate = new();
    private WasapiRecorder? _capture;
    private Channel<byte[]>? _packets;
    private CancellationTokenSource? _cancellation;
    private Task? _sendTask;

    public bool IsRunning
    {
        get { lock (_gate) return _capture is not null; }
    }

    public async Task StartAsync(
        Func<string, CancellationToken, ValueTask> sendConfiguration,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> sendPcm,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_capture is not null) return;
        }

        using var endpoints = new MMDeviceEnumerator();
        using var playback = endpoints.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        if (playback.FriendlyName.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose your speakers or headphones as Windows output. CABLE Input would send your mic back to the phone.");
        var capture = new WasapiRecorderBuilder()
            .WithLoopbackCapture()
            .WithBufferLength(10)
            .WithMmcssThreadPriority("Audio")
            .Build();
        var sourceKind = GetSourceSampleKind(capture.WaveFormat);
        var alignment = capture.WaveFormat.Channels * 2;
        var sourceAlign = capture.WaveFormat.BlockAlign;
        var packetFrames = Math.Min(1200 / alignment, capture.WaveFormat.SampleRate / 200);
        var configuration = DescribeOutputFormat(capture.WaveFormat) + $";packet_frames={packetFrames};stream={Guid.NewGuid():N}";
        await sendConfiguration(configuration, cancellationToken).ConfigureAwait(false);

        var packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(12)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        capture.DataAvailable += (buffer, flags, _, _) =>
        {
            if (buffer.IsEmpty || buffer.Length % sourceAlign != 0) return;
            var copy = (flags & AudioClientBufferFlags.Silent) != 0
                ? new byte[buffer.Length / sourceAlign * alignment]
                : ConvertToPcm16(buffer, sourceKind);
            packets.Writer.TryWrite(copy);
        };
        capture.RecordingStopped += (_, _) => packets.Writer.TryComplete();

        lock (_gate)
        {
            if (_capture is not null)
            {
                capture.Dispose();
                lifetime.Dispose();
                return;
            }
            _capture = capture;
            _packets = packets;
            _cancellation = lifetime;
            _sendTask = Task.Run(async () =>
            {
                var lastConfig = Environment.TickCount64;
                var block = new byte[packetFrames * alignment];
                var used = 0;
                await foreach (var packet in packets.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
                {
                    if (Environment.TickCount64 - lastConfig >= 2000)
                    {
                        await sendConfiguration(configuration, lifetime.Token).ConfigureAwait(false);
                        lastConfig = Environment.TickCount64;
                    }
                    // Preserve sample alignment across arbitrary WASAPI callback sizes.
                    for (int i = 0; i < packet.Length;)
                    {
                        var count = Math.Min(block.Length - used, packet.Length - i);
                        Buffer.BlockCopy(packet, i, block, used, count);
                        used += count;
                        i += count;
                        if (used == block.Length)
                        {
                            await sendPcm(block, lifetime.Token).ConfigureAwait(false);
                            used = 0;
                        }
                    }
                }
            }, CancellationToken.None);
        }
        capture.StartRecording();
    }

    public async Task StopAsync()
    {
        WasapiRecorder? capture;
        Task? sendTask;
        CancellationTokenSource? cancellation;
        lock (_gate)
        {
            capture = _capture;
            sendTask = _sendTask;
            cancellation = _cancellation;
            _capture = null;
            _packets = null;
            _sendTask = null;
            _cancellation = null;
        }
        if (capture is null) return;
        try { capture.StopRecording(); }
        catch (InvalidOperationException) { }
        await cancellation!.CancelAsync().ConfigureAwait(false);
        if (sendTask is not null)
        {
            try { await sendTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        await capture.DisposeAsync().ConfigureAwait(false);
        cancellation.Dispose();
    }

    private static string DescribeOutputFormat(WaveFormat format)
    {
        if (format.Channels is < 1 or > 2)
        {
            throw new NotSupportedException(
                $"The default Windows output uses {format.Channels} channels; Alynt supports mono/stereo output.");
        }

        _ = GetSourceSampleKind(format);
        return $"rate={format.SampleRate};channels={format.Channels};format=s16";
    }

    private static SourceSampleKind GetSourceSampleKind(WaveFormat format) => format.Encoding switch
    {
        WaveFormatEncoding.IeeeFloat when format.BitsPerSample == 32 => SourceSampleKind.Float32,
        WaveFormatEncoding.Pcm when format.BitsPerSample == 16 => SourceSampleKind.Pcm16,
        WaveFormatEncoding.Pcm when format.BitsPerSample == 32 => SourceSampleKind.Pcm32,
        WaveFormatEncoding.Extensible when format is WaveFormatExtensible extensible &&
            extensible.SubFormat == FloatSubFormat && format.BitsPerSample == 32 => SourceSampleKind.Float32,
        WaveFormatEncoding.Extensible when format is WaveFormatExtensible extensible &&
            extensible.SubFormat == PcmSubFormat && format.BitsPerSample == 16 => SourceSampleKind.Pcm16,
        WaveFormatEncoding.Extensible when format is WaveFormatExtensible extensible &&
            extensible.SubFormat == PcmSubFormat && format.BitsPerSample == 32 => SourceSampleKind.Pcm32,
        _ => throw new NotSupportedException($"Unsupported Windows audio mix format: {format}."),
    };

    private static byte[] ConvertToPcm16(ReadOnlySpan<byte> source, SourceSampleKind kind)
    {
        if (kind == SourceSampleKind.Pcm16) return source.ToArray();
        var sampleCount = source.Length / 4;
        var output = new byte[sampleCount * 2];
        for (var index = 0; index < sampleCount; index++)
        {
            var raw = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(index * 4, 4));
            short sample;
            if (kind == SourceSampleKind.Float32)
            {
                var normalized = Math.Clamp(BitConverter.Int32BitsToSingle(raw), -1f, 1f);
                sample = (short)Math.Clamp((int)MathF.Round(normalized * 32767f), short.MinValue, short.MaxValue);
            }
            else
            {
                sample = (short)(raw >> 16);
            }
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(index * 2, 2), sample);
        }
        return output;
    }

    private enum SourceSampleKind { Pcm16, Pcm32, Float32 }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
