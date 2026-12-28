using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Alynt.Desktop.Diagnostics;
using Alynt.Desktop.Models;
using Alynt.Desktop.Networking;
using Alynt.Desktop.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Alynt.Desktop.ViewModels;

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly SettingsStore _settingsStore;
    private readonly AlyntSettings _settings;
    private readonly RemoteInputService _remoteInput = new();
    private readonly ClipboardSyncService _clipboard = new();
    private readonly ClipboardTransferAssembler _clipboardTransfers = new();
    private readonly SemaphoreSlim _clipboardSendLock = new(1, 1);
    private readonly SemaphoreSlim _mediaLifecycleLock = new(1, 1);
    private readonly ScreenCaptureService _screenCapture = new();
    private readonly SpeakerCaptureService _speakerCapture = new();
    private readonly VbCableMicrophoneSink _virtualMicrophone = new();
    private readonly UnityCaptureSink _virtualCamera = new();
    private readonly object _clientLock = new();
    private readonly object _mediaClientLock = new();

    private CancellationTokenSource? _connectionCancellation;
    private Task? _connectionTask;
    private AlyntLanClient? _client;
    private AlyntMediaClient? _mediaClient;
    private volatile bool _connectionDesired;
    private int _changingConnection;
    private int _networkRefreshInProgress;
    private int _networkChangeRequested;

    private string _phoneIp;
    private ConnectionStatus _connectionStatus;
    private string _connectionDetail = "Enter the local IP shown on your phone.";
    private bool _microphoneEnabled;
    private bool _speakerEnabled;
    private bool _cameraEnabled;
    private bool _screenEnabled;
    private bool _remoteControlEnabled;
    private bool _clipboardEnabled;
    private bool _clipboardFeatureAnnounced;
    private bool _clipboardPayloadSupported;
    private bool _mediaConnected;
    private bool _microphoneReceiving;
    private bool _screenStreaming;
    private bool _speakerStreaming;
    private bool _cameraReceiving;
    private string _microphoneFormat = "48 kHz";
    private string _cameraFormat = "Phone camera";
    private string? _microphoneCaptureError;
    private string? _cameraCaptureError;
    private readonly CameraReceiver _receiver;
    private readonly byte[] _previewPixels = new byte[640 * 360 * 4];
    private readonly DispatcherQueueTimer _meters;
    private double _speakerLevel;
    private double _speakerPeak;
    private double _micPeak;
    private volatile bool _muted;
    private string _cameraRate = "";
    private int _legacyCameraRotation;
    private string? _mediaIssue;
    private double _microphoneLevel;
    private SoftwareBitmapSource? _cameraPreviewSource;
    private long _lastCameraPreviewTick;
    private long _cameraStarted, _firstPacket;
    private void MarkCameraPacket()
    {
        if (Interlocked.CompareExchange(ref _firstPacket, Environment.TickCount64, 0) == 0)
            StartupLog.Write($"Camera first complete frame after {Environment.TickCount64 - Interlocked.Read(ref _cameraStarted)} ms.");
    }
    private int _cameraPreviewBusy;
    private int _virtualCameraBusy;
    private int _cameraPreviewGeneration;
    private int _disposed;

    public MainViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _virtualCamera.Foundation.Changed += () => Dispatch(() => OnPropertyChanged(nameof(CameraStatus)));
        _receiver = new CameraReceiver(_virtualCamera, SubmitPreview, () =>
            Dispatch(() => { _cameraFormat = "Decoder error"; OnPropertyChanged(nameof(CameraStatus)); }));
        _receiver.RequestSync = () =>
        {
            if (CameraEnabled && _mediaClient is { } media) _ = media.RequestCameraSyncAsync();
        };
        _meters = dispatcher.CreateTimer();
        _meters.Interval = TimeSpan.FromMilliseconds(50);
        _meters.Tick += (_, _) =>
        {
            var mic = Interlocked.Exchange(ref _micPeak, 0);
            var speaker = Interlocked.Exchange(ref _speakerPeak, 0);
            MicrophoneLevel = _muted || !MicrophoneEnabled ? 0 : Meter(mic, MicrophoneLevel);
            SpeakerLevel = !SpeakerEnabled ? 0 : Meter(speaker, SpeakerLevel);
            if (!MicrophoneEnabled && !SpeakerEnabled) _meters.Stop();
        };
        _settingsStore = new SettingsStore();
        _settings = _settingsStore.Load();
        _phoneIp = _settings.LastPhoneIp;
        if (string.IsNullOrEmpty(_settings.AccessPhoneIp) || _settings.AccessPhoneIp != _phoneIp)
            _settings.ScreenPermissionGranted = _settings.RemoteControlPermissionGranted = false;
        _clipboardEnabled = _settings.ClipboardEnabled;
        _clipboard.LocalTextChanged += OnLocalClipboardTextChanged;
        _virtualMicrophone.AvailabilityChanged += OnVirtualMicrophoneAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    public event EventHandler<UserNotice>? NoticeRaised;

    public string PhoneIp
    {
        get => _phoneIp;
        set => SetProperty(ref _phoneIp, value.Trim());
    }

    public ConnectionStatus Status
    {
        get => _connectionStatus;
        private set
        {
            if (!SetProperty(ref _connectionStatus, value))
            {
                return;
            }
            OnPropertyChanged(nameof(ConnectionLabel));
            OnPropertyChanged(nameof(ConnectButtonLabel));
            OnPropertyChanged(nameof(IsConnected));
            OnPropertyChanged(nameof(ScreenStatus));
            OnPropertyChanged(nameof(RemoteControlStatus));
            OnPropertyChanged(nameof(IsConnectionBusy));
            OnPropertyChanged(nameof(CanEditPhoneIp));
            OnPropertyChanged(nameof(ClipboardStatus));
            UpdateClipboardRuntime();
        }
    }

    public string ConnectionLabel => Status switch
    {
        ConnectionStatus.Disconnected => "Disconnected",
        ConnectionStatus.Connecting => "Connecting",
        ConnectionStatus.Connected => "Connected",
        ConnectionStatus.Reconnecting => "Reconnecting",
        ConnectionStatus.Error => "Connection error",
        _ => "Disconnected",
    };

    public string ConnectionDetail
    {
        get => _connectionDetail;
        private set => SetProperty(ref _connectionDetail, value);
    }

    public string ConnectButtonLabel => IsConnected || _connectionDesired ? "Disconnect" : "Connect";
    public bool IsConnected => Status == ConnectionStatus.Connected;
    public bool IsConnectionBusy => Status is ConnectionStatus.Connecting or ConnectionStatus.Reconnecting;
    public bool CanEditPhoneIp => !_connectionDesired;


    public bool MicrophoneEnabled
    {
        get => _microphoneEnabled;
        private set => SetFeatureProperty(ref _microphoneEnabled, value, nameof(MicrophoneStatus));
    }
    public string MicrophoneStatus => !MicrophoneEnabled
        ? _microphoneCaptureError ?? "Off"
        : _muted ? "Muted on this PC"
        : _microphoneReceiving
            ? _virtualMicrophone.IsRouting
                ? $"VB-CABLE ready · {_microphoneFormat}"
                : $"Receiving · {_microphoneFormat} · VB-CABLE unavailable"
            : _mediaConnected ? "Starting microphone…" : _mediaIssue ?? "Connecting media…";

    public double MicrophoneLevel
    {
        get => _microphoneLevel;
        private set => SetProperty(ref _microphoneLevel, value);
    }

    private static double Meter(double peak, double previous)
    {
        var value = Math.Max(Math.Sqrt(peak), previous * 0.72);
        return value < 0.005 ? 0 : value;
    }

    private static void Peak(ref double field, ReadOnlySpan<byte> pcm)
    {
        var value = CalculatePcm16Peak(pcm);
        var old = Volatile.Read(ref field);
        while (value > old)
        {
            var seen = Interlocked.CompareExchange(ref field, value, old);
            if (seen == old) return;
            old = seen;
        }
    }

    public double SpeakerLevel
    {
        get => _speakerLevel;
        private set => SetProperty(ref _speakerLevel, value);
    }

    public string MuteLabel => _muted ? "Unmute" : "Mute";
    public void ToggleMute()
    {
        _muted = !_muted;
        _virtualMicrophone.SetMuted(_muted);
        Interlocked.Exchange(ref _micPeak, 0);
        MicrophoneLevel = 0;
        OnPropertyChanged(nameof(MuteLabel));
        OnPropertyChanged(nameof(MicrophoneStatus));
    }

    public bool SpeakerEnabled
    {
        get => _speakerEnabled;
        private set => SetFeatureProperty(ref _speakerEnabled, value, nameof(SpeakerStatus));
    }
    public string SpeakerStatus => !SpeakerEnabled
        ? "Off"
        : _speakerStreaming
            ? "Streaming to phone"
            : _mediaConnected ? "Starting audio…" : _mediaIssue ?? "Connecting media…";

    public bool CameraEnabled
    {
        get => _cameraEnabled;
        private set
        {
            if (value && !_cameraEnabled)
            {
                Interlocked.Exchange(ref _firstPacket, 0);
                Interlocked.Exchange(ref _cameraStarted, Environment.TickCount64);
            }
            SetFeatureProperty(ref _cameraEnabled, value, nameof(CameraStatus));
            _virtualCamera.Foundation.SetStreaming(value);
        }
    }
    public string CameraStatus => !CameraEnabled
        ? _cameraCaptureError ?? "Off"
        : _cameraReceiving
            ? $"{_cameraFormat}{_cameraRate} · {VirtualCameraLabel}"
            : _mediaConnected ? "Starting camera…" : _mediaIssue ?? "Connecting media…";

    private string VirtualCameraLabel => _virtualCamera.Foundation.Status ??
        (_virtualCamera.IsInstalled ? "Unity Video Capture" : "Install camera component");

    private Microsoft.UI.Xaml.Media.Stretch _cameraStretch = Microsoft.UI.Xaml.Media.Stretch.Uniform;
    public Microsoft.UI.Xaml.Media.Stretch CameraStretch
    {
        get => _cameraStretch;
        private set => SetProperty(ref _cameraStretch, value);
    }

    public SoftwareBitmapSource? CameraPreviewSource
    {
        get => _cameraPreviewSource;
        private set => SetProperty(ref _cameraPreviewSource, value);
    }

    public bool ScreenEnabled
    {
        get => _screenEnabled;
        private set => SetFeatureProperty(ref _screenEnabled, value, nameof(ScreenStatus));
    }
    public string ScreenStatus => !ScreenPermissionGranted ? "Off"
        : !IsConnected ? "Saved" : !ScreenEnabled ? "Allowed" : _screenStreaming ? "Streaming"
        : _mediaIssue ?? "Connecting…";

    public bool RemoteControlEnabled
    {
        get => _remoteControlEnabled;
        private set => SetFeatureProperty(ref _remoteControlEnabled, value, nameof(RemoteControlStatus));
    }
    public string RemoteControlStatus => !RemoteControlPermissionGranted ? "Off"
        : !IsConnected ? "Saved" : !RemoteControlEnabled ? "Allowed" : _screenStreaming ? "Active" : "Waiting for screen";

    public bool ClipboardEnabled
    {
        get => _clipboardEnabled;
        private set
        {
            if (!SetProperty(ref _clipboardEnabled, value))
            {
                return;
            }
            OnPropertyChanged(nameof(ClipboardStatus));
            UpdateClipboardRuntime();
        }
    }
    public string ClipboardStatus => !ClipboardEnabled
        ? "Off"
        : !IsConnected
            ? "On · waiting for phone"
            : _clipboardPayloadSupported
                ? "On · syncing text"
                : "Update Android app";

    public bool ScreenPermissionGranted => _settings.ScreenPermissionGranted;
    public bool RemoteControlPermissionGranted => _settings.RemoteControlPermissionGranted;

    public async Task ToggleConnectionAsync()
    {
        if (Interlocked.Exchange(ref _changingConnection, 1) != 0) return;
        try
        {
            if (_connectionDesired) await DisconnectAsync();
            else await ConnectAsync();
        }
        catch (Exception ex)
        {
            StartupLog.WriteException("Changing connection", ex);
            RaiseNotice(NoticeSeverity.Error, "Connection error", ex.Message);
        }
        finally { Volatile.Write(ref _changingConnection, 0); }
    }

    public async Task ConnectAsync()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_connectionDesired)
        {
            return;
        }
        if (!TryParseLocalIpv4(PhoneIp, out var address))
        {
            RaiseNotice(
                NoticeSeverity.Error,
                "Invalid phone IP",
                "Enter the private IPv4 address displayed by Alynt on your phone, such as 192.168.1.42.");
            return;
        }

        if (_settings.AccessPhoneIp != address.ToString())
        {
            _settings.ScreenPermissionGranted = _settings.RemoteControlPermissionGranted = false;
            _settings.AccessPhoneIp = address.ToString();
            OnPropertyChanged(nameof(ScreenPermissionGranted));
            OnPropertyChanged(nameof(RemoteControlPermissionGranted));
            NotifyMediaStatusesChanged();
        }
        _settings.LastPhoneIp = address.ToString();
        PhoneIp = _settings.LastPhoneIp;
        _connectionDesired = true;
        NotifyConnectionIntentChanged();
        Dispatch(ResetRemoteSessionState);
        var lifetime = _connectionCancellation = new CancellationTokenSource();
        var token = lifetime.Token;
        _connectionTask = Task.Run(() => RunConnectionLoopAsync(address, token), CancellationToken.None);
        await SaveSettingsAsync();
    }

    private async Task SaveSettingsAsync()
    {
        try { await _settingsStore.SaveAsync(_settings).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StartupLog.WriteException("Saving settings", error);
            Dispatch(() => RaiseNotice(NoticeSeverity.Warning, "Settings could not be saved", error.Message));
        }
    }

    public async Task DisconnectAsync()
    {
        _connectionDesired = false;
        NotifyConnectionIntentChanged();

        var cancellation = Interlocked.Exchange(ref _connectionCancellation, null);
        if (cancellation is not null)
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
        }

        AlyntLanClient? client;
        lock (_clientLock)
        {
            client = _client;
            _client = null;
        }
        if (client is not null)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }

        var task = Interlocked.Exchange(ref _connectionTask, null);
        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Explicit disconnect owns cancellation.
            }
        }
        cancellation?.Dispose();
        Dispatch(() =>
        {
            ResetRemoteSessionState();
            SetConnectionStatus(
                ConnectionStatus.Disconnected,
                "Enter the local IP shown on your phone.");
        });
    }

    public async Task SetClipboardEnabledAsync(bool enabled)
    {
        _clipboardFeatureAnnounced = false;
        ClipboardEnabled = enabled;
        _settings.ClipboardEnabled = enabled;
        await SaveSettingsAsync().ConfigureAwait(false);
        await SendFeatureAsync(FeatureId.ClipboardSync, enabled).ConfigureAwait(false);

        _clipboardFeatureAnnounced = enabled && IsConnected && _clipboardPayloadSupported;
        Dispatch(() =>
        {
            OnPropertyChanged(nameof(ClipboardStatus));
            UpdateClipboardRuntime();
            if (enabled && IsConnected && !_clipboardPayloadSupported)
            {
                RaiseNotice(
                    NoticeSeverity.Warning,
                    "Android update required",
                    "This phone app does not advertise text clipboard support. Install and open the matching Alynt debug APK; the connection will stay online.");
            }
        });
    }

    public Task SetScreenAccessAsync(bool enabled) => SetPermissionAsync(FeatureId.ScreenView, enabled);
    public Task SetRemoteAccessAsync(bool enabled) => SetPermissionAsync(FeatureId.RemoteControl, enabled);

    private async Task RunConnectionLoopAsync(IPAddress address, CancellationToken cancellationToken)
    {
        var retry = 0;
        while (_connectionDesired && !cancellationToken.IsCancellationRequested)
        {
            var fastRetry = false;
            Dispatch(() => SetConnectionStatus(
                retry == 0 ? ConnectionStatus.Connecting : ConnectionStatus.Reconnecting,
                retry == 0
                    ? $"Connecting to {address}:{LanProtocol.DefaultPort}…"
                    : $"Connection lost. Retrying {address}…"));

            await using var client = new AlyntLanClient { EnableCameraAvc = VideoCodec.Available() };
            using var mediaLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task? mediaTask = null;
            void HandleControlFrame(object? sender, ProtocolFrame frame)
            {
                OnFrameReceived(sender, frame);
                if (frame.Kind == MessageKind.Accept)
                {
                    mediaTask = StartMediaSessionAsync(client, mediaLifetime.Token);
                }
            }
            client.FrameReceived += HandleControlFrame;
            lock (_clientLock)
            {
                _client = client;
            }

            try
            {
                await client.ConnectAndRunAsync(address, cancellationToken).ConfigureAwait(false);
                retry = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (
                Interlocked.Exchange(ref _networkChangeRequested, 0) != 0)
            {
                fastRetry = true;
                retry = 0;
                Dispatch(() => SetConnectionStatus(
                    ConnectionStatus.Reconnecting,
                    "Network route changed. Reconnecting to the phone…"));
            }
            catch (Exception error) when (error is IOException or SocketException or TimeoutException or InvalidOperationException)
            {
                StartupLog.WriteException($"Connection to {address} failed", error);
                fastRetry = Interlocked.Exchange(ref _networkChangeRequested, 0) != 0;
                retry = fastRetry ? 0 : retry + 1;
                Dispatch(() =>
                {
                    ResetRemoteSessionState();
                    SetConnectionStatus(
                        fastRetry ? ConnectionStatus.Reconnecting : ConnectionStatus.Error,
                        fastRetry
                            ? "Network route changed. Reconnecting to the phone…"
                            : $"{error.Message} Retrying automatically.");
                });
            }
            finally
            {
                await mediaLifetime.CancelAsync().ConfigureAwait(false);
                if (mediaTask is not null)
                {
                    try { await mediaTask.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (mediaLifetime.IsCancellationRequested) { }
                }
                await StopMediaSessionAsync().ConfigureAwait(false);
                client.FrameReceived -= HandleControlFrame;
                lock (_clientLock)
                {
                    if (ReferenceEquals(_client, client))
                    {
                        _client = null;
                    }
                }
            }

            if (!_connectionDesired || cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var retryDelay = fastRetry
                ? TimeSpan.FromMilliseconds(300)
                : TimeSpan.FromSeconds(Math.Min(10, 1 << Math.Min(retry, 3)));
            await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs args)
    {
        if (!_connectionDesired || Volatile.Read(ref _disposed) != 0 ||
            Interlocked.Exchange(ref _networkRefreshInProgress, 1) != 0)
        {
            return;
        }
        _ = RefreshConnectionForNetworkChangeAsync();
    }

    private async Task RefreshConnectionForNetworkChangeAsync()
    {
        try
        {
            await Task.Delay(350).ConfigureAwait(false);
            if (!_connectionDesired || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            AlyntLanClient? client;
            lock (_clientLock)
            {
                client = _client;
            }
            if (client is null)
            {
                return;
            }

            Interlocked.Exchange(ref _networkChangeRequested, 1);
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The normal disconnect path already completed this refresh.
        }
        finally
        {
            Interlocked.Exchange(ref _networkRefreshInProgress, 0);
        }
    }

    private void OnFrameReceived(object? sender, ProtocolFrame frame)
    {
        switch (frame.Kind)
        {
            case MessageKind.Accept:
            {
                _clipboardPayloadSupported = sender is AlyntLanClient acceptedClient && acceptedClient.SupportsClipboardText;
                _clipboardFeatureAnnounced = false;
                Dispatch(() =>
                {
                    SetConnectionStatus(
                        ConnectionStatus.Connected,
                        "Phone connected.");
                    OnPropertyChanged(nameof(ClipboardStatus));
                    NotifyMediaStatusesChanged();
                });
                _ = SendInitialStateAsync();
                break;
            }
            case MessageKind.Feature:
                HandleFeatureFrame(frame.Payload);
                break;
            case MessageKind.PermissionRequest:
                HandlePermissionRequest(frame.Payload);
                break;
            case MessageKind.RemoteInput:
                HandleRemoteInput(frame.Payload);
                break;
            case MessageKind.ClipboardBegin:
            case MessageKind.ClipboardChunk:
            case MessageKind.ClipboardEnd:
                HandleClipboardFrame(frame);
                break;
        }
    }

    private void HandleFeatureFrame(string payload)
    {
        var fields = LanProtocol.ParseFields(payload);
        if (!fields.TryGetValue("name", out var name) ||
            !FeatureIdExtensions.TryParseWireName(name, out var feature) ||
            !fields.TryGetValue("enabled", out var value))
        {
            return;
        }
        var enabled = value is "1" or "true";
        if (value is not ("1" or "true" or "0" or "false"))
        {
            return;
        }

        Dispatch(() =>
        {
            switch (feature)
            {
                case FeatureId.PhoneMicrophone:
                    _microphoneCaptureError = enabled ? null : fields.GetValueOrDefault("error");
                    MicrophoneEnabled = enabled;
                    if (!enabled)
                    {
                        _microphoneReceiving = false;
                        _virtualMicrophone.Reset();
                        MicrophoneLevel = 0;
                    }
                    OnPropertyChanged(nameof(MicrophoneStatus));
                    break;
                case FeatureId.PhoneSpeaker: SpeakerEnabled = enabled; break;
                case FeatureId.PhoneCamera:
                    _cameraCaptureError = enabled ? null : fields.GetValueOrDefault("error");
                    CameraEnabled = enabled;
                    if (!enabled)
                    {
                        _cameraReceiving = false;
                        _cameraRate = "";
                        _receiver.Reset();
                        Interlocked.Increment(ref _cameraPreviewGeneration);
                        Volatile.Write(ref _legacyCameraRotation, 0);
                        CameraPreviewSource = null;
                    }
                    OnPropertyChanged(nameof(CameraStatus));
                    break;
                case FeatureId.ScreenView: ScreenEnabled = enabled && ScreenPermissionGranted; break;
                case FeatureId.RemoteControl: RemoteControlEnabled = enabled && RemoteControlPermissionGranted; break;
                case FeatureId.ClipboardSync:
                    _clipboardFeatureAnnounced = enabled && _clipboardPayloadSupported;
                    ClipboardEnabled = enabled;
                    _settings.ClipboardEnabled = enabled;
                    _ = SaveSettingsAsync();
                    break;
            }
            if (MicrophoneEnabled || SpeakerEnabled) _meters.Start();
            _ = UpdateMediaRuntimeAsync();
        });
    }

    private void OnMediaFrameReceived(object? sender, MediaFrame frame)
    {
        switch (frame.Kind)
        {
            case MediaMessageKind.ScreenSync:
                if (_screenStreaming) _screenCapture.RequestSync();
                break;
            case MediaMessageKind.MicrophoneConfig:
            {
                var configuration = System.Text.Encoding.UTF8.GetString(frame.Payload.Span);
                var fields = LanProtocol.ParseFields(configuration);
                var rate = fields.TryGetValue("rate", out var rateText) && int.TryParse(rateText, out var parsedRate)
                    ? parsedRate / 1_000d
                    : 48d;
                var channels = fields.TryGetValue("channels", out var channelText) ? channelText : "1";
                _microphoneFormat = $"{rate:0.#} kHz · {(channels == "2" ? "stereo" : "mono")}";
                try
                {
                    _virtualMicrophone.Configure(configuration);
                }
                catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException or NotSupportedException)
                {
                    StartupLog.WriteException("Could not open VB-CABLE playback endpoint", error);
                }
                Dispatch(NotifyMediaStatusesChanged);
                break;
            }
            case MediaMessageKind.MicrophonePcm:
                if (!MicrophoneEnabled) return;
                if (!_microphoneReceiving)
                {
                    _microphoneReceiving = true;
                    Dispatch(() => OnPropertyChanged(nameof(MicrophoneStatus)));
                }
                if (_muted) return;
                _virtualMicrophone.TryWrite(frame.Sequence, frame.Payload.Span);
                Peak(ref _micPeak, frame.Payload.Span);
                break;
            case MediaMessageKind.CameraConfig:
            {
                var fields = LanProtocol.ParseFields(System.Text.Encoding.UTF8.GetString(frame.Payload.Span));
                var width = fields.TryGetValue("width", out var widthText) ? widthText : "?";
                var height = fields.TryGetValue("height", out var heightText) ? heightText : "?";
                var facing = fields.TryGetValue("facing", out var facingText) ? facingText : "camera";
                var quality = fields.GetValueOrDefault("quality", $"{width}×{height}");
                if (fields.TryGetValue("rotation", out var rotationText) &&
                    int.TryParse(rotationText, out var rotation) && rotation is 0 or 90 or 180 or 270)
                {
                    Volatile.Write(ref _legacyCameraRotation, rotation);
                }
                _cameraFormat = (facing == "front" ? "Front camera" : "Rear camera") + $" · {quality}";
                Dispatch(NotifyMediaStatusesChanged);
                break;
            }
            case MediaMessageKind.CameraAvc:
                if (!CameraEnabled) return;
                MarkCameraPacket();
                _receiver.Submit(frame);
                break;
            case MediaMessageKind.CameraJpeg:
            {
                if (!CameraEnabled || frame.Payload.Length < 4) return;
                MarkCameraPacket();
                var firstCameraFrame = !_cameraReceiving;
                _cameraReceiving = true;
                if (firstCameraFrame) Dispatch(() => OnPropertyChanged(nameof(CameraStatus)));
                var rotation = (frame.Flags & 4) != 0
                    ? (frame.Flags & 3) * 90
                    : Volatile.Read(ref _legacyCameraRotation);
                QueueCameraPreview(frame.Payload, rotation, (frame.Flags & 32) != 0);
                break;
            }
        }
    }


    private void OnMediaConnectionFailed(object? sender, Exception error)
    {
        StartupLog.WriteException("Media receive loop stopped", error);
        _mediaConnected = false;
        _mediaIssue = "Media connection lost";
        _virtualCamera.Foundation.SetEnabled(false);
        _microphoneReceiving = false;
        _cameraReceiving = false;
        Interlocked.Increment(ref _cameraPreviewGeneration);
        Dispatch(() =>
        {
            CameraPreviewSource = null;
            MicrophoneLevel = 0;
            NotifyMediaStatusesChanged();
        });
    }

    private void OnVirtualMicrophoneAvailabilityChanged(object? sender, EventArgs eventArgs) =>
        Dispatch(() => OnPropertyChanged(nameof(MicrophoneStatus)));

    private void SubmitPreview(VideoCodec decoder)
    {
        if (!CameraEnabled || Interlocked.CompareExchange(ref _cameraPreviewBusy, 1, 0) != 0) return;
        var generation = Volatile.Read(ref _cameraPreviewGeneration);
        decoder.RenderTo(_previewPixels, 640, 360, false);
        if (!_dispatcher.TryEnqueue(async () =>
        {
            try
            {
                if (!CameraEnabled || generation != Volatile.Read(ref _cameraPreviewGeneration)) return;
                using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(_previewPixels.AsBuffer(),
                    BitmapPixelFormat.Bgra8, 640, 360, BitmapAlphaMode.Premultiplied);
                CameraStretch = Microsoft.UI.Xaml.Media.Stretch.Uniform;
                var source = CameraPreviewSource ?? new SoftwareBitmapSource();
                await source.SetBitmapAsync(bitmap);
                if (!CameraEnabled || generation != Volatile.Read(ref _cameraPreviewGeneration)) return;
                CameraPreviewSource = source;
                if (!_cameraReceiving)
                {
                    StartupLog.Write($"Camera first preview after {Environment.TickCount64 - Interlocked.Read(ref _cameraStarted)} ms.");
                    _cameraReceiving = true;
                    OnPropertyChanged(nameof(CameraStatus));
                }
            }
            catch (Exception e) { StartupLog.WriteException("Preview update failed", e); }
            finally { Interlocked.Exchange(ref _cameraPreviewBusy, 0); }
        })) Interlocked.Exchange(ref _cameraPreviewBusy, 0);
    }

    private void QueueCameraPreview(ReadOnlyMemory<byte> jpeg, int rotation, bool fit)
    {
        if (Interlocked.CompareExchange(ref _virtualCameraBusy, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try { _virtualCamera.TryWriteJpeg(jpeg, rotation, fit); }
                finally { Interlocked.Exchange(ref _virtualCameraBusy, 0); }
            });
        }

        var now = Environment.TickCount64;
        const int minimumFrameInterval = 16;
        if (now - Interlocked.Read(ref _lastCameraPreviewTick) < minimumFrameInterval ||
            Interlocked.CompareExchange(ref _cameraPreviewBusy, 1, 0) != 0)
        {
            return;
        }
        Interlocked.Exchange(ref _lastCameraPreviewTick, now);
        var generation = Volatile.Read(ref _cameraPreviewGeneration);
        if (!_dispatcher.TryEnqueue(() => _ = DecodeCameraPreviewAsync(jpeg.ToArray(), rotation, generation, fit)))
        {
            Interlocked.Exchange(ref _cameraPreviewBusy, 0);
        }
    }

    private async Task DecodeCameraPreviewAsync(byte[] jpeg, int rotation, int generation, bool fit)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(jpeg);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var scale = Math.Min(1d, 640d / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            var transform = new BitmapTransform
            {
                ScaledWidth = Math.Max(1u, (uint)(decoder.PixelWidth * scale)),
                ScaledHeight = Math.Max(1u, (uint)(decoder.PixelHeight * scale)),
                Rotation = rotation switch
                {
                    90 => BitmapRotation.Clockwise90Degrees,
                    180 => BitmapRotation.Clockwise180Degrees,
                    270 => BitmapRotation.Clockwise270Degrees,
                    _ => BitmapRotation.None,
                },
            };
            using var bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            if (!CameraEnabled || generation != Volatile.Read(ref _cameraPreviewGeneration)) return;
            CameraStretch = fit ? Microsoft.UI.Xaml.Media.Stretch.Uniform : Microsoft.UI.Xaml.Media.Stretch.UniformToFill;
            var source = CameraPreviewSource ?? new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);
            if (CameraEnabled && generation == Volatile.Read(ref _cameraPreviewGeneration))
            {
                CameraPreviewSource = source;
            }
        }
        catch (Exception error)
        {
            StartupLog.WriteException("Camera preview frame was rejected", error);
        }
        finally
        {
            Interlocked.Exchange(ref _cameraPreviewBusy, 0);
        }
    }

    private static double CalculatePcm16Peak(ReadOnlySpan<byte> pcm)
    {
        var peak = 0;
        for (var index = 0; index + 1 < pcm.Length; index += 2)
        {
            var sample = Math.Abs((int)System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(
                pcm.Slice(index, 2)));
            if (sample > peak) peak = sample;
        }
        return Math.Min(1d, peak / 32768d);
    }

    private void HandlePermissionRequest(string payload)
    {
        var fields = LanProtocol.ParseFields(payload);
        if (!fields.TryGetValue("name", out var name) ||
            !FeatureIdExtensions.TryParseWireName(name, out var feature) ||
            feature is not (FeatureId.ScreenView or FeatureId.RemoteControl))
        {
            return;
        }

        var alreadyGranted = feature == FeatureId.ScreenView
            ? _settings.ScreenPermissionGranted
            : _settings.RemoteControlPermissionGranted;
        _ = SendPermissionAsync(feature, alreadyGranted ? PermissionState.Granted : PermissionState.Denied, alreadyGranted);
    }

    private void HandleRemoteInput(string payload)
    {
        if (!_settings.RemoteControlPermissionGranted || !RemoteControlEnabled ||
            !_settings.ScreenPermissionGranted || !ScreenEnabled || !_screenStreaming)
        {
            return;
        }
        if (!_remoteInput.TryInject(payload))
        {
            Dispatch(() => RaiseNotice(
                NoticeSeverity.Warning,
                "Remote input was blocked",
                "Windows did not accept the remote input. Elevated or secure-desktop windows cannot be controlled."));
        }
    }

    private void HandleClipboardFrame(ProtocolFrame frame)
    {
        if (!ClipboardEnabled || !IsConnected)
        {
            _clipboardTransfers.Reset();
            return;
        }

        if (_clipboardTransfers.TryAccept(frame, out var text) && !_clipboard.ApplyRemoteText(text))
        {
            Dispatch(() => RaiseNotice(
                NoticeSeverity.Warning,
                "Clipboard is busy",
                "Windows could not update the clipboard. Copy again after the current clipboard app releases it."));
        }
    }

    private void OnLocalClipboardTextChanged(string text)
    {
        if (!ClipboardEnabled || !IsConnected)
        {
            return;
        }
        _ = SendClipboardTextAsync(text);
    }

    private async Task SendClipboardTextAsync(string text)
    {
        await _clipboardSendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            AlyntLanClient? client;
            lock (_clientLock)
            {
                client = _client;
            }
            if (client?.IsConnected != true || !ClipboardEnabled ||
                !_clipboardPayloadSupported || !_clipboardFeatureAnnounced)
            {
                return;
            }

            foreach (var frame in ClipboardTransfer.CreateFrames(text))
            {
                await client.SendAsync(frame).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidOperationException or ObjectDisposedException)
        {
            // The current transfer is discarded; the next copy or reconnect starts a fresh transfer.
        }
        finally
        {
            _clipboardSendLock.Release();
        }
    }

    private async Task SendInitialStateAsync()
    {
        try
        {
            await SendFeatureAsync(FeatureId.ClipboardSync, ClipboardEnabled).ConfigureAwait(false);
            _clipboardFeatureAnnounced = ClipboardEnabled && IsConnected && _clipboardPayloadSupported;
            Dispatch(() =>
            {
                OnPropertyChanged(nameof(ClipboardStatus));
                UpdateClipboardRuntime();
                if (ClipboardEnabled && IsConnected && !_clipboardPayloadSupported)
                {
                    RaiseNotice(
                        NoticeSeverity.Warning,
                        "Clipboard compatibility mode",
                        "Update Alynt on your phone to use clipboard text sync.");
                }
            });
            await SendPermissionAsync(
                FeatureId.ScreenView,
                _settings.ScreenPermissionGranted ? PermissionState.Granted : PermissionState.Unknown,
                _settings.ScreenPermissionGranted).ConfigureAwait(false);
            await SendPermissionAsync(
                FeatureId.RemoteControl,
                _settings.RemoteControlPermissionGranted ? PermissionState.Granted : PermissionState.Unknown,
                _settings.RemoteControlPermissionGranted).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException)
        {
            Dispatch(() => RaiseNotice(
                NoticeSeverity.Warning,
                "State sync delayed",
                "Alynt will resend the current state after the connection recovers."));
        }
    }

    private async Task SetPermissionAsync(FeatureId feature, bool granted)
    {
        if (granted && !IsConnected) return;
        if (feature == FeatureId.ScreenView)
        {
            _settings.ScreenPermissionGranted = granted;
            if (!granted) ScreenEnabled = false;
            OnPropertyChanged(nameof(ScreenPermissionGranted));
        }
        else
        {
            _settings.RemoteControlPermissionGranted = granted;
            if (!granted) RemoteControlEnabled = false;
            OnPropertyChanged(nameof(RemoteControlPermissionGranted));
        }
        NotifyMediaStatusesChanged();
        var notify = SendPermissionAsync(feature, granted ? PermissionState.Granted : PermissionState.Revoked, granted);
        var media = UpdateMediaRuntimeAsync();
        try { await Task.WhenAll(notify, media, _settingsStore.SaveAsync(_settings)); }
        catch (Exception ex)
        {
            StartupLog.WriteException("Changing access", ex);
            RaiseNotice(NoticeSeverity.Warning, "Could not finish changing access", ex.Message);
        }
    }

    private Task SendFeatureAsync(FeatureId feature, bool enabled) => SendFrameIfConnectedAsync(
        new ProtocolFrame(
            MessageKind.Feature,
            $"name={feature.ToWireName()};enabled={(enabled ? 1 : 0)}"));

    private Task SendPermissionAsync(
        FeatureId feature,
        PermissionState state,
        bool remembered) => SendFrameIfConnectedAsync(
        new ProtocolFrame(
            MessageKind.Permission,
            $"name={feature.ToWireName()};state={state.ToWireName()};remembered={(remembered ? 1 : 0)}"));

    private async Task SendFrameIfConnectedAsync(ProtocolFrame frame)
    {
        AlyntLanClient? client;
        lock (_clientLock)
        {
            client = _client;
        }
        if (client?.IsConnected != true)
        {
            return;
        }
        try
        {
            await client.SendAsync(frame).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidOperationException or ObjectDisposedException)
        {
            // The reconnect loop will synchronize state after the next ACCEPT.
        }
    }

    private void SetConnectionStatus(ConnectionStatus status, string detail)
    {
        Status = status;
        ConnectionDetail = detail;
    }

    private void ResetRemoteSessionState()
    {
        _microphoneCaptureError = null;
        _cameraCaptureError = null;
        _mediaIssue = null;
        Volatile.Write(ref _legacyCameraRotation, 0);
        Interlocked.Increment(ref _cameraPreviewGeneration);
        _clipboardTransfers.Reset();
        _clipboardFeatureAnnounced = false;
        _clipboardPayloadSupported = false;
        MicrophoneEnabled = false;
        SpeakerEnabled = false;
        CameraEnabled = false;
        ScreenEnabled = false;
        RemoteControlEnabled = false;
        _mediaConnected = false;
        _microphoneReceiving = false;
        _screenStreaming = false;
        _speakerStreaming = false;
        _cameraReceiving = false;
        MicrophoneLevel = 0;
        CameraPreviewSource = null;
        OnPropertyChanged(nameof(ClipboardStatus));
        NotifyMediaStatusesChanged();
    }

    private async Task StartMediaSessionAsync(AlyntLanClient controlClient, CancellationToken cancellationToken)
    {
        if (controlClient.MediaPort == 0)
        {
            _mediaIssue = "Phone could not open UDP";
            Dispatch(() =>
            {
                ConnectionDetail = "Phone connected, but Alynt could not open a media port on the phone.";
                NotifyMediaStatusesChanged();
            });
            return;
        }
        if (!controlClient.SupportsMediaUdpV2 || string.IsNullOrWhiteSpace(controlClient.SessionId) ||
            !IPAddress.TryParse(PhoneIp, out var phoneAddress))
        {
            _mediaIssue = "Update Alynt on your phone";
            Dispatch(NotifyMediaStatusesChanged);
            return;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = new AlyntMediaClient { ScreenAvc = controlClient.SupportsScreenAvc };
            candidate.StatisticsUpdated += (_, stats) => Dispatch(() =>
            {
                if (!CameraEnabled || !ReferenceEquals(_mediaClient, candidate)) return;
                _cameraRate = $" · {stats.CameraFramesPerSecond:0} fps";
                OnPropertyChanged(nameof(CameraStatus));
            });
            candidate.FrameReceived += OnMediaFrameReceived;
            candidate.ConnectionFailed += OnMediaConnectionFailed;
            var connected = false;
            try
            {
                await candidate.ConnectAsync(phoneAddress, controlClient.MediaPort,
                    controlClient.SessionId, cancellationToken, controlClient.LocalAddress, controlClient.VideoPort).ConfigureAwait(false);
                connected = true;
            }
            catch (Exception error) when (error is IOException or SocketException or TimeoutException or InvalidOperationException)
            {
                StartupLog.WriteException($"UDP media attempt {attempt + 1} failed", error);
            }
            finally
            {
                if (!connected)
                {
                    candidate.FrameReceived -= OnMediaFrameReceived;
                    candidate.ConnectionFailed -= OnMediaConnectionFailed;
                    await candidate.DisposeAsync().ConfigureAwait(false);
                }
            }

            if (!connected)
            {
                if (attempt < 2) await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken).ConfigureAwait(false);
                continue;
            }

            lock (_mediaClientLock)
            {
                _mediaClient = candidate;
            }
            StartupLog.Write($"Media UDP audio={controlClient.MediaPort}, video={(candidate.SeparateVideo ? controlClient.VideoPort : controlClient.MediaPort)}, AVC={controlClient.EnableCameraAvc}.");
            _mediaConnected = true;
            _virtualCamera.Foundation.SetEnabled(true);
            _mediaIssue = null;
            Dispatch(() =>
            {
                ConnectionDetail = "Phone and media connected.";
                NotifyMediaStatusesChanged();
            });
            await UpdateMediaRuntimeAsync().ConfigureAwait(false);
            return;
        }

        _mediaIssue = "UDP did not connect";
        Dispatch(() =>
        {
            ConnectionDetail = "Phone connected, but media received no UDP reply. Reconnect to retry.";
            NotifyMediaStatusesChanged();
        });
    }

    private async Task UpdateMediaRuntimeAsync()
    {
        await _mediaLifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            AlyntMediaClient? mediaClient;
            lock (_mediaClientLock) mediaClient = _mediaClient;
            var mediaReady = mediaClient?.IsConnected == true && IsConnected;

            var shouldStreamScreen = mediaReady && ScreenEnabled && _settings.ScreenPermissionGranted;
            if (shouldStreamScreen && !_screenCapture.IsRunning)
            {
                _screenCapture.Start(
                    (jpeg, token) => mediaClient!.SendScreenJpegAsync(jpeg, token),
                    mediaClient!.ScreenAvc ? mediaClient.SendScreenAvcAsync : null,
                    error =>
                    {
                        _screenStreaming = false;
                        StartupLog.WriteException("Screen streaming failed", error);
                        Dispatch(() =>
                        {
                            NotifyMediaStatusesChanged();
                            RaiseNotice(
                                NoticeSeverity.Warning,
                                "Screen streaming stopped",
                                error.Message);
                        });
                    });
                _screenStreaming = true;
            }
            else if (!shouldStreamScreen && _screenCapture.IsRunning)
            {
                await _screenCapture.StopAsync().ConfigureAwait(false);
                _screenStreaming = false;
            }

            var shouldStreamSpeaker = mediaReady && SpeakerEnabled;
            if (shouldStreamSpeaker && !_speakerCapture.IsRunning)
            {
                try
                {
                    await _speakerCapture.StartAsync(
                        (configuration, token) => mediaClient!.SendSpeakerConfigAsync(configuration, token),
                        (pcm, token) =>
                        {
                            Peak(ref _speakerPeak, pcm.Span);
                            return mediaClient!.SendSpeakerPcmAsync(pcm, token);
                        }).ConfigureAwait(false);
                    _speakerStreaming = true;
                }
                catch (Exception error) when (error is NotSupportedException or InvalidOperationException)
                {
                    _speakerStreaming = false;
                    StartupLog.WriteException("Speaker capture failed", error);
                    Dispatch(() => RaiseNotice(
                        NoticeSeverity.Warning,
                        "Windows audio format is not supported",
                        error.Message));
                }
            }
            else if (!shouldStreamSpeaker && _speakerCapture.IsRunning)
            {
                await _speakerCapture.StopAsync().ConfigureAwait(false);
                _speakerStreaming = false;
            }
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            StartupLog.WriteException("Media streaming stopped", error);
            _screenStreaming = false;
            _speakerStreaming = false;
        }
        finally
        {
            _mediaLifecycleLock.Release();
            Dispatch(NotifyMediaStatusesChanged);
        }
    }

    private async Task StopMediaSessionAsync()
    {
        await _mediaLifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _screenCapture.StopAsync().ConfigureAwait(false);
            await _speakerCapture.StopAsync().ConfigureAwait(false);
            AlyntMediaClient? mediaClient;
            lock (_mediaClientLock)
            {
                mediaClient = _mediaClient;
                _mediaClient = null;
            }
            if (mediaClient is not null)
            {
                mediaClient.FrameReceived -= OnMediaFrameReceived;
                mediaClient.ConnectionFailed -= OnMediaConnectionFailed;
                await mediaClient.DisposeAsync().ConfigureAwait(false);
            }
            _mediaConnected = false;
            _microphoneReceiving = false;
            _virtualMicrophone.Reset();
            _screenStreaming = false;
            _speakerStreaming = false;
            _cameraReceiving = false;
            _cameraRate = "";
            _receiver.Reset();
            _virtualCamera.Foundation.SetEnabled(false);
            Dispatch(() =>
            {
                MicrophoneLevel = 0;
                CameraPreviewSource = null;
            });
        }
        finally
        {
            _mediaLifecycleLock.Release();
            Dispatch(NotifyMediaStatusesChanged);
        }
    }

    private void NotifyMediaStatusesChanged()
    {
        OnPropertyChanged(nameof(MicrophoneStatus));
        OnPropertyChanged(nameof(SpeakerStatus));
        OnPropertyChanged(nameof(CameraStatus));
        OnPropertyChanged(nameof(ScreenStatus));
        OnPropertyChanged(nameof(RemoteControlStatus));
    }

    private void NotifyConnectionIntentChanged()
    {
        Dispatch(() =>
        {
            OnPropertyChanged(nameof(ConnectButtonLabel));
            OnPropertyChanged(nameof(CanEditPhoneIp));
        });
    }

    private void UpdateClipboardRuntime() =>
        _clipboard.SetEnabled(
            ClipboardEnabled && IsConnected &&
            _clipboardPayloadSupported && _clipboardFeatureAnnounced);

    private void RaiseNotice(NoticeSeverity severity, string title, string message) =>
        NoticeRaised?.Invoke(this, new UserNotice(severity, title, message));

    private void Dispatch(Action action)
    {
        if (_dispatcher.HasThreadAccess)
        {
            action();
        }
        else
        {
            _dispatcher.TryEnqueue(() => action());
        }
    }

    private static string MediaFeatureStatus(bool enabled) => enabled
        ? "Not available"
        : "Off";

    private static bool TryParseLocalIpv4(string value, out IPAddress address)
    {
        address = IPAddress.None;
        if (!IPAddress.TryParse(value, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }
        var bytes = parsed.GetAddressBytes();
        var isPrivate = bytes[0] == 10 ||
            (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
            (bytes[0] == 192 && bytes[1] == 168) ||
            (bytes[0] == 169 && bytes[1] == 254) ||
            bytes[0] == 127;
        if (!isPrivate)
        {
            return false;
        }
        address = parsed;
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        await DisconnectAsync().ConfigureAwait(false);
        _clipboard.LocalTextChanged -= OnLocalClipboardTextChanged;
        _virtualMicrophone.AvailabilityChanged -= OnVirtualMicrophoneAvailabilityChanged;
        await _clipboard.DisposeAsync().ConfigureAwait(false);
        _virtualMicrophone.Dispose();
        await _receiver.DisposeAsync().ConfigureAwait(false);
        _virtualCamera.Dispose();
        _clipboardTransfers.Dispose();
        await _screenCapture.DisposeAsync().ConfigureAwait(false);
        await _speakerCapture.DisposeAsync().ConfigureAwait(false);
        _mediaLifecycleLock.Dispose();
    }
}
