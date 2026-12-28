using System;
using System.IO;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Alynt.Desktop.Networking;

public sealed class AlyntLanClient : IAsyncDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private TcpClient? _client;
    private NetworkStream? _stream;
    private int _disposed;

    public event EventHandler<ProtocolFrame>? FrameReceived;

    public bool IsConnected => _client?.Connected == true && _stream is not null;
    public IReadOnlySet<string> PeerCapabilities { get; private set; } =
        new HashSet<string>(StringComparer.Ordinal);
    public string PeerAppVersion { get; private set; } = "legacy";
    public string SessionId { get; private set; } = string.Empty;
    public bool EnableCameraAvc { get; init; }
    public int VideoPort { get; private set; }
    public bool SupportsScreenAvc { get; private set; }
    public int MediaPort { get; private set; } = MediaProtocol.DefaultPort;
    public bool SupportsClipboardText =>
        PeerCapabilities.Contains(ProtocolCapabilities.ClipboardTextV1);
    public bool SupportsScreenMjpeg =>
        PeerCapabilities.Contains(ProtocolCapabilities.ScreenMjpegV1);
    public bool SupportsSpeakerPcm =>
        PeerCapabilities.Contains(ProtocolCapabilities.SpeakerPcmV1);
    public bool SupportsMicrophonePcm =>
        PeerCapabilities.Contains(ProtocolCapabilities.MicrophonePcmV1);
    public bool SupportsCameraJpeg =>
        PeerCapabilities.Contains(ProtocolCapabilities.CameraJpegV1);
    public bool SupportsMediaUdpV2 =>
        PeerCapabilities.Contains(ProtocolCapabilities.MediaUdpV2);
    public IPAddress? LocalAddress => (_client?.Client.LocalEndPoint as IPEndPoint)?.Address;

    public async Task ConnectAndRunAsync(IPAddress phoneAddress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_client is not null)
        {
            throw new InvalidOperationException("This client instance has already been used.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetime.Token);
        var token = linked.Token;

        _client = new TcpClient(AddressFamily.InterNetwork)
        {
            NoDelay = true,
        };
        using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(7));
        ProtocolFrame response;
        try
        {
            await _client.ConnectAsync(phoneAddress, LanProtocol.DefaultPort, handshakeTimeout.Token).ConfigureAwait(false);
            ConfigureKeepAlive(_client.Client);
            _stream = _client.GetStream();
            await SendAsync(
                new ProtocolFrame(MessageKind.Hello,
                    $"id={Environment.MachineName};name=Alynt Desktop;app=windows-v1.4.0;caps={ProtocolCapabilities.Advertised}{(EnableCameraAvc ? ",camera_avc" : "")}"),
                handshakeTimeout.Token).ConfigureAwait(false);
            response = await LanProtocol.ReadAsync(_stream, handshakeTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The phone did not answer the connection request.");
        }
        if (response.Kind == MessageKind.Reject)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(response.Payload) ? "The phone rejected this session." : response.Payload);
        }
        if (response.Kind != MessageKind.Accept)
        {
            throw new InvalidDataException($"Expected ACCEPT, received {response.Kind}.");
        }

        var responseFields = LanProtocol.ParseFields(response.Payload);
        PeerAppVersion = responseFields.TryGetValue("app", out var peerApp) && !string.IsNullOrWhiteSpace(peerApp)
            ? peerApp
            : "legacy";
        SessionId = responseFields.TryGetValue("session", out var sessionId) ? sessionId : string.Empty;
        MediaPort = responseFields.TryGetValue("media_port", out var portText) &&
            int.TryParse(portText, out var mediaPort) && mediaPort is >= 0 and <= 65_535
                ? mediaPort
                : MediaProtocol.DefaultPort;
        VideoPort = responseFields.TryGetValue("video_port", out var vp) && int.TryParse(vp, out var port)
            && port is > 0 and <= 65535 ? port : 0;
        SupportsScreenAvc = responseFields.GetValueOrDefault("screen_avc") == "1";
        PeerCapabilities = ProtocolCapabilities.Parse(response.Payload);

        FrameReceived?.Invoke(this, response);
        while (!token.IsCancellationRequested)
        {
            var frame = await LanProtocol.ReadAsync(_stream, token).ConfigureAwait(false);
            if (frame.Kind == MessageKind.Ping)
            {
                await SendAsync(new ProtocolFrame(MessageKind.Pong), token).ConfigureAwait(false);
                continue;
            }
            if (frame.Kind == MessageKind.Goodbye)
            {
                return;
            }
            FrameReceived?.Invoke(this, frame);
        }
    }

    public async ValueTask SendAsync(
        ProtocolFrame frame,
        CancellationToken cancellationToken = default)
    {
        var stream = _stream ?? throw new InvalidOperationException("Alynt is not connected.");
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LanProtocol.WriteAsync(stream, frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_stream is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await SendAsync(new ProtocolFrame(MessageKind.Goodbye), timeout.Token).ConfigureAwait(false);
            }
            catch (Exception) when (!_lifetime.IsCancellationRequested)
            {
                // The peer may already be gone; disposal still owns closing the socket.
            }
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        _stream?.Dispose();
        _client?.Dispose();
        _writeLock.Dispose();
        _lifetime.Dispose();
    }

    private static void ConfigureKeepAlive(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (SocketException)
        {
            // KeepAlive itself remains active on systems that reject per-socket tuning.
        }
    }
}
