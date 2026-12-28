using System;
using Alynt.Desktop.Networking;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Alynt.Desktop.Services;

/// <summary>
/// Routes the phone's PCM stream only to VB-CABLE's render endpoint. Windows
/// applications record the paired CABLE Output endpoint as a virtual microphone.
/// This deliberately never changes the system default playback device, avoiding
/// accidental game/system-audio feedback into the virtual microphone.
/// </summary>
public sealed class VbCableMicrophoneSink : IDisposable
{
    private const int RequestedLatencyMilliseconds = 10;
    private sealed class RealtimeProvider(WaveFormat format) : IWaveProvider
    {
        public WaveFormat WaveFormat { get; } = format;
        public readonly MicPlayout Queue = new();
        public int Read(Span<byte> dst) => Queue.Read(dst);
    }
    private readonly object _gate = new();
    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _device;
    private WasapiPlayer? _output;
    private MicPlayout? _buffer;
    private WaveFormat? _format;
    private bool _disposed;

    public event EventHandler? AvailabilityChanged;

    public bool IsRouting
    {
        get
        {
            lock (_gate)
            {
                return _output is not null;
            }
        }
    }

    public string EndpointName
    {
        get
        {
            lock (_gate) return _device?.FriendlyName ?? "VB-CABLE not detected";
        }
    }

    public bool Configure(string configuration)
    {
        var fields = LanProtocol.ParseFields(configuration);
        if (!fields.TryGetValue("rate", out var rateText) ||
            !int.TryParse(rateText, out var sampleRate) ||
            sampleRate != 48000 ||
            !fields.TryGetValue("channels", out var channelsText) ||
            !int.TryParse(channelsText, out var channels) ||
            channels != 1 ||
            !fields.TryGetValue("format", out var sampleFormat) ||
            !string.Equals(sampleFormat, "s16", StringComparison.Ordinal))
        {
            return false;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var nextFormat = new WaveFormat(sampleRate, 16, channels);
            if (_output is not null && WaveFormatsMatch(_format, nextFormat)) return true;
            StopLocked();

            var endpoint = FindCableInputLocked();
            if (endpoint is null)
            {
                AvailabilityChanged?.Invoke(this, EventArgs.Empty);
                return false;
            }

            var provider = new RealtimeProvider(nextFormat);
            provider.Queue.SetMuted(_muted);
            var output = new WasapiPlayerBuilder()
                .WithDevice(endpoint)
                .WithSharedMode()
                .WithEventSync()
                .WithLatency(RequestedLatencyMilliseconds)
                .WithLowLatency(required: false)
                .WithMmcssThreadPriority("Pro Audio")
                .Build();
            try
            {
                output.Init(provider);
                output.Play();
            }
            catch
            {
                output.Dispose();
                endpoint.Dispose();
                throw;
            }

            _device = endpoint;
            _format = nextFormat;
            _buffer = provider.Queue;
            _output = output;
            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
    }

    private bool _muted;
    public void SetMuted(bool muted)
    {
        lock (_gate)
        {
            _muted = muted;
            _buffer?.SetMuted(muted);
        }
    }

    public void TryWrite(int sequence, ReadOnlySpan<byte> pcm)
    {
        if (pcm.IsEmpty) return;
        lock (_gate)
        {
            if (_disposed || _muted || _buffer is null) return;
            _buffer.Add(sequence, pcm);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_buffer is { } q) Diagnostics.StartupLog.Write($"Mic playout totals: missed={q.Missing}, trimmed={q.Skipped}, late={q.Late}");
            _buffer?.ClearBuffer();
        }
    }

    private MMDevice? FindCableInputLocked()
    {
        _enumerator ??= new MMDeviceEnumerator();
        foreach (var endpoint in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            var name = endpoint.FriendlyName;
            if (name.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("CABLE Input (VB-Audio", StringComparison.OrdinalIgnoreCase))
            {
                return endpoint;
            }
            endpoint.Dispose();
        }
        return null;
    }

    private void StopLocked()
    {
        try { _output?.Stop(); }
        catch { }
        _output?.Dispose();
        _device?.Dispose();
        _output = null;
        _device = null;
        _buffer = null;
        _format = null;
    }

    private static bool WaveFormatsMatch(WaveFormat? left, WaveFormat right) =>
        left is not null && left.SampleRate == right.SampleRate &&
        left.BitsPerSample == right.BitsPerSample && left.Channels == right.Channels;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
            _enumerator?.Dispose();
            _enumerator = null;
        }
    }
}
