using System;
using System.IO;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Alynt.Desktop.Networking;

public sealed class AlyntMediaClient : IAsyncDisposable
{
    private readonly SemaphoreSlim _datagramWriteLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly MediaFrameAssembler _assembler = new();
    private Socket? _socket;
    private AlyntMediaClient? _video;
    public bool ScreenAvc { get; init; }
    public bool SeparateVideo => _video?.IsConnected == true;
    private Task? _receiveTask;
    private int _disposed;
    private int _sequence;
    private int _screenSequence;
    private int _speakerSequence;
    private long _statisticsWindowStarted = Stopwatch.GetTimestamp();
    private long _statisticsWindowBytes;
    private int _statisticsWindowCameraFrames;

    public event EventHandler<MediaFrame>? FrameReceived;
    public event EventHandler<Exception>? ConnectionFailed;
    public event EventHandler<MediaStatistics>? StatisticsUpdated;

    public bool IsConnected => _socket is not null && Volatile.Read(ref _disposed) == 0;

    public async Task ConnectAsync(
        IPAddress phoneAddress,
        int port,
        string sessionId,
        CancellationToken cancellationToken,
        IPAddress? localAddress = null, int videoPort = 0)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new InvalidDataException("The phone did not provide a media session token.");
        }

        // Authenticate video before the audio HELLO starts the phone sources.
        if (videoPort > 0 && videoPort != port)
        {
            var video = new AlyntMediaClient();
            try
            {
                video.FrameReceived += (_, f) => FrameReceived?.Invoke(this, f);
                video.StatisticsUpdated += (_, stats) => StatisticsUpdated?.Invoke(this, stats);
                video.ConnectionFailed += (_, error) => ConnectionFailed?.Invoke(this, error);
                await video.ConnectAsync(phoneAddress, videoPort, sessionId, cancellationToken, localAddress).ConfigureAwait(false);
                _video = video;
            }
            catch (Exception e) when (e is SocketException or TimeoutException or IOException)
            {
                await video.DisposeAsync().ConfigureAwait(false);
                // Keep media on UDP if the LAN filters the additional port.
            }
            catch
            {
                await video.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetime.Token);
        var token = linked.Token;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        {
            SendBufferSize = 4 * 1024 * 1024,
            ReceiveBufferSize = 4 * 1024 * 1024,
        };
        _socket = socket;
        socket.Bind(new IPEndPoint(localAddress ?? IPAddress.Any, 0));
        socket.Connect(new IPEndPoint(phoneAddress, port));
        // A delayed ACCEPT for any of the retries is valid for this socket.
        var helloSequence = Interlocked.Increment(ref _sequence);
        Exception? lastError = null;
        const int attempts = 4;
        for (var attempt = 0; attempt < attempts && !token.IsCancellationRequested; attempt++)
        {
            await SendAsync(
                MediaFrame.Text(MediaMessageKind.Hello, $"session={sessionId}", helloSequence)
                    with { Flags = (ushort)(_video == null ? 16 : 0) },
                token).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(650));
                var response = await ReceiveFrameAsync(socket, timeout.Token).ConfigureAwait(false);
                if (response.Kind == MediaMessageKind.Reject)
                {
                    throw new InvalidOperationException(Encoding.UTF8.GetString(response.Payload.Span));
                }
                if (response.Kind == MediaMessageKind.Accept && response.Sequence == helloSequence)
                {
                    _receiveTask = Task.Run(
                        () => ReceiveLoopAsync(_lifetime.Token),
                        CancellationToken.None);
                    return;
                }
                lastError = new InvalidDataException($"Expected UDP media ACCEPT, received {response.Kind}.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                lastError = new TimeoutException("The phone did not answer the UDP media handshake.");
            }
        }

        token.ThrowIfCancellationRequested();
        socket.Dispose();
        _socket = null;
        throw lastError ?? new TimeoutException("Unable to establish the UDP media session.");
    }

    public async Task RequestCameraSyncAsync()
    {
        try
        {
            await SendAsync(new MediaFrame(MediaMessageKind.CameraSync, ReadOnlyMemory<byte>.Empty),
                _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or InvalidOperationException) { }
    }

    public ValueTask SendScreenJpegAsync(
        ReadOnlyMemory<byte> jpeg,
        CancellationToken cancellationToken = default) =>
        (_video ?? this).SendAsync(new MediaFrame(
            MediaMessageKind.ScreenJpeg,
            jpeg,
            Interlocked.Increment(ref _sequence),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000), cancellationToken);

    public ValueTask SendScreenAvcAsync(ReadOnlyMemory<byte> packet, bool key, CancellationToken token) =>
        (_video ?? this).SendAsync(new MediaFrame(MediaMessageKind.ScreenAvc, packet,
            Interlocked.Increment(ref _screenSequence), Environment.TickCount64 * 1000, (ushort)(key ? 8 : 0)), token);

    public async ValueTask SendSpeakerConfigAsync(
        string configuration,
        CancellationToken cancellationToken = default)
    {
        var frame = MediaFrame.Text(
            MediaMessageKind.SpeakerConfig,
            configuration,
            Interlocked.Increment(ref _sequence));
        for (var repeat = 0; repeat < 3; repeat++)
        {
            await SendAsync(frame, cancellationToken).ConfigureAwait(false);
        }
    }

    private byte[]? _speakerPair;
    private int _pairFirst;

    // One writer per stream. The sender reuses the PCM buffer as soon as we return.
    public async ValueTask SendSpeakerPcmAsync(
        ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken = default)
    {
        var id = Interlocked.Increment(ref _speakerSequence);
        var now = Environment.TickCount64 * 1000;
        await SendAsync(new MediaFrame(MediaMessageKind.SpeakerPcm, pcm, id, now), cancellationToken)
            .ConfigureAwait(false);
        if ((id & 1) != 0)
        {
            if (_speakerPair?.Length != pcm.Length) _speakerPair = new byte[pcm.Length];
            pcm.CopyTo(_speakerPair);
            _pairFirst = id;
        }
        else if (_speakerPair?.Length == pcm.Length && id - _pairFirst == 1)
        {
            for (int i = 0; i < pcm.Length; i++) _speakerPair[i] ^= pcm.Span[i];
            await SendAsync(new MediaFrame(MediaMessageKind.SpeakerRepair, _speakerPair, id, now), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async ValueTask SendAsync(MediaFrame frame, CancellationToken cancellationToken)
    {
        var socket = _socket ?? throw new InvalidOperationException("Alynt UDP media is not connected.");
        var packets = MediaProtocol.Encode(frame);
        for (var index = 0; index < packets.Count; index++)
        {
            await _datagramWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(packets[index], SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                _datagramWriteLock.Release();
            }
            // Release the scheduler periodically so realtime audio can interleave
            // with a large JPEG instead of waiting behind the entire video frame.
            if (frame.Kind == MediaMessageKind.ScreenJpeg && index % 8 == 7)
            {
                await Task.Yield();
            }
        }
    }

    private readonly byte[] _receiveBuffer = new byte[MediaProtocol.MaximumDatagramBytes];
    private async Task<MediaFrame> ReceiveFrameAsync(Socket socket, CancellationToken cancellationToken)
    {
        var buffer = _receiveBuffer;
        while (!cancellationToken.IsCancellationRequested)
        {
            var received = await socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken)
                .ConfigureAwait(false);
            _statisticsWindowBytes += received;
            if (MediaProtocol.TryDecode(buffer.AsSpan(0, received), out var fragment) &&
                _assembler.TryAccept(fragment, out var frame))
            {
                if (frame.Kind is MediaMessageKind.CameraJpeg or MediaMessageKind.CameraAvc)
                {
                    _statisticsWindowCameraFrames++;
                }
                PublishStatisticsIfDue();
                return frame;
            }
            PublishStatisticsIfDue();
        }
        throw new OperationCanceledException(cancellationToken);
    }

    private void PublishStatisticsIfDue()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_statisticsWindowStarted, now);
        if (elapsed < TimeSpan.FromSeconds(1)) return;

        var seconds = Math.Max(0.001, elapsed.TotalSeconds);
        var statistics = new MediaStatistics(
            CameraFramesPerSecond: _statisticsWindowCameraFrames / seconds,
            InboundMegabitsPerSecond: _statisticsWindowBytes * 8d / seconds / 1_000_000d,
            DroppedFrames: _assembler.DroppedFrames,
            DuplicateFragments: _assembler.DuplicateFragments);
        _statisticsWindowStarted = now;
        _statisticsWindowBytes = 0;
        _statisticsWindowCameraFrames = 0;
        if (_video is null) StatisticsUpdated?.Invoke(this, statistics);
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var socket = _socket ?? throw new InvalidOperationException("Alynt UDP media is not connected.");
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await ReceiveFrameAsync(socket, cancellationToken).ConfigureAwait(false);
                FrameReceived?.Invoke(this, frame);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            ConnectionFailed?.Invoke(this, error);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        _socket?.Dispose();
        _socket = null;
        if (_receiveTask is not null)
        {
            try { await _receiveTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        if (_video != null) await _video.DisposeAsync().ConfigureAwait(false);
        _assembler.Reset();
        _datagramWriteLock.Dispose();
        _lifetime.Dispose();
    }
}

public readonly record struct MediaStatistics(
    double CameraFramesPerSecond,
    double InboundMegabitsPerSecond,
    long DroppedFrames,
    long DuplicateFragments);
