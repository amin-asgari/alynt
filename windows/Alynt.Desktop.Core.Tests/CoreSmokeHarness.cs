using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Alynt.Desktop.Networking;

namespace Alynt.Desktop.Core.Tests;

public static class CoreSmokeHarness
{
    public static async Task<string> RunAsync()
    {
        await VerifyProtocolRoundTripAsync().ConfigureAwait(false);
        await VerifyMediaProtocolRoundTripAsync().ConfigureAwait(false);
        await VerifyMediaClientSessionAsync().ConfigureAwait(false);
        await VerifyIsolatedStreamsAsync();
        VerifyMicPlayout();
        VerifyMuteNotification();
        VerifyCameraRecovery();
        VerifyClipboardTransferRoundTrip();
        await VerifyWindowsInitiatedSessionAsync().ConfigureAwait(false);
        return "PASS: dual UDP AVC/PCM, control/media protocols, capabilities, chunked clipboard, Windows HELLO, Android ACCEPT, PING/PONG, feature and permission frames.";
    }

    private sealed class FeatureProbe : Alynt.Desktop.ViewModels.ObservableObject
    {
        private bool _enabled;
        public bool MicrophoneEnabled
        {
            get => _enabled;
            set => SetFeatureProperty(ref _enabled, value, "MicrophoneStatus");
        }
    }

    private static void VerifyMuteNotification()
    {
        var probe = new FeatureProbe();
        var events = new List<string?>();
        probe.PropertyChanged += (_, e) => events.Add(e.PropertyName);
        probe.MicrophoneEnabled = true;
        probe.MicrophoneEnabled = true;
        probe.MicrophoneEnabled = false;
        Require(events.SequenceEqual(new[]{"MicrophoneEnabled","MicrophoneStatus","MicrophoneEnabled","MicrophoneStatus"}),
            "Mute IsEnabled binding did not receive feature changes");
        Console.WriteLine("PASS: Mute enable/disable notifications");
    }

    private static void VerifyCameraRecovery()
    {
        var data = Enumerable.Range(0,19373).Select(i => (byte)(i*17+i/257)).ToArray();
        var packets = MediaProtocol.Encode(new MediaFrame(MediaMessageKind.CameraAvc, data, 92, 123, 44));
        for (int miss=0;miss<packets.Count;miss++)
        {
            var a = new MediaFrameAssembler();
            var results = new List<MediaFrame>();
            void Feed(byte[] p) {
                Require(MediaProtocol.TryDecode(p, out var part), "Repair decode");
                if (a.TryAccept(part,out var complete)) results.Add(complete);
            }
            for (int group=0;group*8<packets.Count;group++)
            {
                var parity = new byte[1200];
                int start=group*8, end=Math.Min(start+8,packets.Count);
                for(int n=start;n<end;n++)
                    for(int i=28;i<packets[n].Length;i++) parity[i-28]^=packets[n][i];
                var repair = MediaProtocol.Encode(new MediaFrame(MediaMessageKind.CameraRepair, parity,
                    92, ((long)data.Length<<16) | (uint)group, 44)).Single();
                for(int n=start;n<end;n++) {
                    if(n!=miss) Feed(packets[n]);
                    if(n==start+1 && group==miss/8) Feed(repair);
                }
                Feed(repair);
            }
            Feed(packets[miss]);
            Require(results.Count==1 && results[0].Payload.Span.SequenceEqual(data) &&
                results[0].TimestampMicros==123 && a.RecoveredFragments==1, "IDR camera repair " + miss);
        }
        Console.WriteLine("PASS: recovered every dropped IDR fragment, including partial tail");
    }

    private static void VerifyMicPlayout()
    {
        var queue = new Alynt.Desktop.Services.MicPlayout();
        static byte[] Packet(short level)
        {
            var bytes = new byte[960];
            for (int i=0;i<960;i+=2) System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i), level);
            return bytes;
        }
        static short At(byte[] b, int i) => System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(i*2));
        queue.Add(1,Packet(10000));
        queue.Add(3,Packet(12000));
        queue.Add(2,Packet(11000));
        queue.Add(2,Packet(32000));
        var dst = new byte[2880];
        queue.Read(dst.AsSpan(0,320));
        queue.Read(dst.AsSpan(320));
        Require(At(dst,479)==10000 && At(dst,959)==11000 && At(dst,1439)==12000, "Mic reorder");
        queue.Add(5, Packet(-12000));
        queue.Read(dst.AsSpan(0,1920));
        Require(queue.Missing==1 && Math.Abs(At(dst,0)-12000)<200 && Math.Abs((int)At(dst,480))<200 &&
            At(dst,959)==-12000, "Missing mic packet must be faded");
        queue.Add(4, Packet(12000));
        Require(queue.Late==1,"Late audio replayed");
        for (int i=6;i<18;i++) queue.Add(i,Packet(8000));
        queue.Read(dst);
        Require(queue.Skipped==9 && At(dst,1439)==8000, "Burst recovery");
        queue.Add(18,Packet(9000));
        queue.SetMuted(true);
        for (int i=19;i<25;i++) queue.Add(i,Packet(10000));
        queue.Read(dst);
        Require(dst.All(x=>x==0),"Mute leaked current mic data");
        queue.SetMuted(false);
        queue.Read(dst);
        Require(dst.All(x=>x==0),"Unmute replayed stale mic data");
        for (int i=25;i<29;i++) queue.Add(i,Packet(8000));
        queue.Read(dst);
        Require(At(dst,479)==8000,"Unmute did not resume");
        queue.ClearBuffer();
        queue.Read(dst);
        Require(dst.All(x=>x==0),"Mute leaked stale mic data");
        Console.WriteLine("PASS: PCM reorder, missing packet fade, delayed duplicates, burst recovery, mute");
    }

    private static void VerifyClipboardTransferRoundTrip()
    {
        var expected = string.Concat(Enumerable.Repeat("Alynt • Unicode • 🚀\n", 12_000));
        using var assembler = new ClipboardTransferAssembler();
        var completed = false;
        var actual = string.Empty;

        foreach (var frame in ClipboardTransfer.CreateFrames(expected))
        {
            if (assembler.TryAccept(frame, out var value))
            {
                completed = true;
                actual = value;
            }
        }

        Require(completed, "Clipboard transfer did not complete.");
        Require(actual == expected, "Clipboard text changed during chunked transfer.");
    }

    private static async Task VerifyProtocolRoundTripAsync()
    {
        Require(
            !ProtocolCapabilities.Parse("session=legacy").Contains(ProtocolCapabilities.ClipboardTextV1),
            "A legacy peer must not be treated as clipboard-capable.");
        await using var stream = new MemoryStream();
        var expected = new ProtocolFrame(MessageKind.Feature, "name=clipboard_sync;enabled=1");
        await LanProtocol.WriteAsync(stream, expected).ConfigureAwait(false);
        stream.Position = 0;
        var actual = await LanProtocol.ReadAsync(stream).ConfigureAwait(false);
        Require(expected == actual, "Protocol frame did not round-trip.");
    }

    private static Task VerifyMediaProtocolRoundTripAsync()
    {
        var payload = new byte[180_000];
        Random.Shared.NextBytes(payload);
        var expected = new MediaFrame(
            MediaMessageKind.CameraJpeg,
            payload,
            Sequence: 27,
            TimestampMicros: 991_337,
            Flags: 7);
        var assembler = new MediaFrameAssembler();
        MediaFrame actual = default;
        var completed = false;
        foreach (var datagram in MediaProtocol.Encode(expected).Reverse())
        {
            Require(MediaProtocol.TryDecode(datagram, out var fragment), "UDP media datagram was invalid.");
            if (assembler.TryAccept(fragment, out actual)) completed = true;
        }
        Require(completed, "Fragmented UDP media frame did not reassemble.");
        Require(actual.Kind == expected.Kind, "Media kind did not round-trip.");
        Require(actual.Sequence == expected.Sequence, "Media sequence did not round-trip.");
        Require(actual.TimestampMicros == expected.TimestampMicros, "Media timestamp did not round-trip.");
        Require(actual.Flags == expected.Flags, "Camera rotation flags did not survive reassembly.");
        Require(actual.Payload.Span.SequenceEqual(payload), "Binary media payload changed in transit.");
        return Task.CompletedTask;
    }

    private static async Task VerifyIsolatedStreamsAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var audio = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var video = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var a = new MediaFrameAssembler();
        var v = new MediaFrameAssembler();
        var server = Task.Run(async () =>
        {
            var (helloV, peerV) = await ReceiveUdpFrameAsync(video, v, token);
            Require(helloV.Kind == MediaMessageKind.Hello, "Missing video handshake");
            await SendUdpFrameAsync(video, peerV, new MediaFrame(MediaMessageKind.Accept, default, helloV.Sequence), token);
            var (helloA, peerA) = await ReceiveUdpFrameAsync(audio, a, token);
            Require(helloA.Kind == MediaMessageKind.Hello && peerV.Port != peerA.Port, "Shared socket");
            await SendUdpFrameAsync(audio, peerA, new MediaFrame(MediaMessageKind.Accept, default, helloA.Sequence), token);
            var missing = MediaProtocol.Encode(new MediaFrame(MediaMessageKind.CameraAvc, new byte[6000], 1));
            await video.SendAsync(missing[0], peerV, token);
            await SendUdpFrameAsync(audio, peerA, new MediaFrame(MediaMessageKind.MicrophonePcm, new byte[960], 7), token);
            await SendUdpFrameAsync(video, peerV, new MediaFrame(MediaMessageKind.CameraAvc, new byte[24000], 2, Flags:8), token);
            var (speaker, _) = await ReceiveUdpFrameAsync(audio, a, token);
            var (second, _) = await ReceiveUdpFrameAsync(audio, a, token);
            var (repair, _) = await ReceiveUdpFrameAsync(audio, a, token);
            Require(second.Sequence == 2 && repair.Kind == MediaMessageKind.SpeakerRepair &&
                repair.Sequence == 2 && repair.Payload.Length == 1200 &&
                repair.Payload.Span[0] == 0x5a && repair.Payload.Span[1199] == 0x5a, "Speaker XOR pair");
            var (screen, _) = await ReceiveUdpFrameAsync(video, v, token);
            Require(speaker.Kind == MediaMessageKind.SpeakerPcm && speaker.Payload.Length == 1200 && speaker.Sequence == 1, "Speaker routing");
            Require(screen.Kind == MediaMessageKind.ScreenAvc && screen.Flags == 8 && screen.Payload.Length == 12000, "Screen routing");
        }, token);
        await using var client = new AlyntMediaClient();
        var mic = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cam = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameReceived += (_, f) =>
        {
            if (f.Kind == MediaMessageKind.MicrophonePcm && f.Payload.Length == 960) mic.TrySetResult(true);
            if (f.Kind == MediaMessageKind.CameraAvc && f.Flags == 8 && f.Payload.Length == 24000) cam.TrySetResult(true);
        };
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)audio.Client.LocalEndPoint!).Port,
            "test", token, IPAddress.Loopback, ((IPEndPoint)video.Client.LocalEndPoint!).Port);
        Require(client.SeparateVideo, "No video socket");
        await Task.WhenAll(client.SendSpeakerPcmAsync(new byte[1200], token).AsTask(),
            client.SendScreenAvcAsync(new byte[12000], true, token).AsTask());
        await client.SendSpeakerPcmAsync(Enumerable.Repeat((byte)0x5a, 1200).ToArray(), token);
        await Task.WhenAll(server, mic.Task, cam.Task).WaitAsync(token);
    }

    private static async Task VerifyMediaClientSessionAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var serverTask = Task.Run(async () =>
        {
            var assembler = new MediaFrameAssembler();
            var (hello, remote) = await ReceiveUdpFrameAsync(server, assembler, timeout.Token)
                .ConfigureAwait(false);
            Require(hello.Kind == MediaMessageKind.Hello, "Media client did not start with UDP HELLO.");
            Require(
                System.Text.Encoding.UTF8.GetString(hello.Payload.Span) == "session=media-core-test",
                "Media session token changed in transit.");
            // Drop the first HELLO to exercise the real client's UDP retry.
            var (retry, retryAddress) = await ReceiveUdpFrameAsync(server, assembler, timeout.Token)
                .ConfigureAwait(false);
            Require(retry.Kind == MediaMessageKind.Hello && retry.Sequence == hello.Sequence &&
                retryAddress.Equals(remote), "UDP retry changed handshake identity or source endpoint.");
            await SendUdpFrameAsync(
                server,
                remote,
                new MediaFrame(MediaMessageKind.Accept, ReadOnlyMemory<byte>.Empty, hello.Sequence),
                timeout.Token).ConfigureAwait(false);
            await SendUdpFrameAsync(server, remote,
                new MediaFrame(MediaMessageKind.MicrophonePcm, new byte[] { 1, 2, 3, 4 }, 8), timeout.Token)
                .ConfigureAwait(false);
            await SendUdpFrameAsync(server, remote,
                new MediaFrame(MediaMessageKind.CameraJpeg, new byte[8_000], 9, Flags: 5), timeout.Token)
                .ConfigureAwait(false);

            var sawScreen = false;
            var sawAudioConfig = false;
            var sawAudio = false;
            while (!sawScreen || !sawAudioConfig || !sawAudio)
            {
                var (frame, _) = await ReceiveUdpFrameAsync(server, assembler, timeout.Token)
                    .ConfigureAwait(false);
                sawScreen |= frame.Kind == MediaMessageKind.ScreenJpeg && frame.Payload.Length == 4;
                sawAudioConfig |= frame.Kind == MediaMessageKind.SpeakerConfig;
                sawAudio |= frame.Kind == MediaMessageKind.SpeakerPcm && frame.Payload.Length == 6;
            }
        }, timeout.Token);

        await using var client = new AlyntMediaClient();
        var microphone = new TaskCompletionSource<MediaFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var camera = new TaskCompletionSource<MediaFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameReceived += (_, frame) =>
        {
            if (frame.Kind == MediaMessageKind.MicrophonePcm) microphone.TrySetResult(frame);
            if (frame.Kind == MediaMessageKind.CameraJpeg) camera.TrySetResult(frame);
        };
        await client.ConnectAsync(
            IPAddress.Loopback,
            port,
            "media-core-test",
            timeout.Token,
            IPAddress.Loopback).ConfigureAwait(false);
        await client.SendScreenJpegAsync(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, timeout.Token)
            .ConfigureAwait(false);
        await client.SendSpeakerConfigAsync("rate=48000;channels=2;format=f32", timeout.Token)
            .ConfigureAwait(false);
        await client.SendSpeakerPcmAsync(new byte[] { 1, 2, 3, 4, 5, 6 }, timeout.Token)
            .ConfigureAwait(false);
        await serverTask.ConfigureAwait(false);
        Require((await microphone.Task.WaitAsync(timeout.Token)).Payload.Length == 4, "Phone microphone UDP payload missing.");
        var cameraFrame = await camera.Task.WaitAsync(timeout.Token);
        Require(cameraFrame.Payload.Length == 8_000 && cameraFrame.Flags == 5, "Phone camera UDP payload missing.");
    }

    private static async Task<(MediaFrame Frame, IPEndPoint Remote)> ReceiveUdpFrameAsync(
        UdpClient socket,
        MediaFrameAssembler assembler,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var result = await socket.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (MediaProtocol.TryDecode(result.Buffer, out var fragment) &&
                assembler.TryAccept(fragment, out var frame))
            {
                return (frame, result.RemoteEndPoint);
            }
        }
    }

    private static async Task SendUdpFrameAsync(
        UdpClient socket,
        IPEndPoint remote,
        MediaFrame frame,
        CancellationToken cancellationToken)
    {
        foreach (var packet in MediaProtocol.Encode(frame))
        {
            await socket.SendAsync(packet, remote, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task VerifyWindowsInitiatedSessionAsync()
    {
        var frames = new ConcurrentQueue<ProtocolFrame>();
        var clipboardCapabilityObserved = false;
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var listener = new TcpListener(IPAddress.Loopback, LanProtocol.DefaultPort);
        listener.Start(1);
        try
        {
            var serverTask = RunMockAndroidAsync(listener, timeout.Token);
            await using var client = new AlyntLanClient();
            client.FrameReceived += (_, frame) =>
            {
                frames.Enqueue(frame);
                if (frame.Kind == MessageKind.Accept)
                {
                    accepted.TrySetResult();
                }
            };
            var clientTask = client.ConnectAndRunAsync(IPAddress.Loopback, timeout.Token);
            var firstHandshakeResult = await Task.WhenAny(accepted.Task, clientTask, serverTask)
                .ConfigureAwait(false);
            if (!ReferenceEquals(firstHandshakeResult, accepted.Task))
            {
                await firstHandshakeResult.ConfigureAwait(false);
            }
            await accepted.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            clipboardCapabilityObserved = client.SupportsClipboardText;
            foreach (var frame in ClipboardTransfer.CreateFrames("Windows → Android • Unicode"))
            {
                await client.SendAsync(frame, timeout.Token).ConfigureAwait(false);
            }
            await clientTask.ConfigureAwait(false);
            await serverTask.ConfigureAwait(false);
        }
        finally
        {
            listener.Stop();
        }

        Require(frames.Any(frame => frame.Kind == MessageKind.Accept), "ACCEPT was not observed.");
        Require(clipboardCapabilityObserved, "Clipboard capability was not negotiated.");
        Require(
            frames.Any(frame => frame.Kind == MessageKind.Feature && frame.Payload.Contains("screen_view", StringComparison.Ordinal)),
            "Feature state was not observed.");
        Require(
            frames.Any(frame => frame.Kind == MessageKind.PermissionRequest && frame.Payload.Contains("remote_control", StringComparison.Ordinal)),
            "Permission request was not observed.");
        using var clipboard = new ClipboardTransferAssembler();
        var clipboardReceived = frames.Any(frame =>
            clipboard.TryAccept(frame, out var text) && text == "Android → Windows • Unicode");
        Require(clipboardReceived, "Android clipboard transfer was not observed.");
    }

    private static async Task RunMockAndroidAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using var socket = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
        await using var stream = socket.GetStream();
        var hello = await LanProtocol.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        Require(hello.Kind == MessageKind.Hello, "Windows did not start with HELLO.");
        Require(
            ProtocolCapabilities.Parse(hello.Payload).Contains(ProtocolCapabilities.ClipboardTextV1),
            "Windows did not advertise clipboard capability.");

        await LanProtocol.WriteAsync(
            stream,
            new ProtocolFrame(
                MessageKind.Accept,
                $"session=windows-core-test;app=android-v1.4.0;caps={ProtocolCapabilities.ClipboardTextV1}"),
            cancellationToken).ConfigureAwait(false);
        await LanProtocol.WriteAsync(
            stream,
            new ProtocolFrame(MessageKind.Feature, "name=screen_view;enabled=1"),
            cancellationToken).ConfigureAwait(false);
        await LanProtocol.WriteAsync(
            stream,
            new ProtocolFrame(MessageKind.PermissionRequest, "name=remote_control"),
            cancellationToken).ConfigureAwait(false);
        foreach (var frame in ClipboardTransfer.CreateFrames("Android → Windows • Unicode"))
        {
            await LanProtocol.WriteAsync(stream, frame, cancellationToken).ConfigureAwait(false);
        }

        using var clipboard = new ClipboardTransferAssembler();
        var clipboardReceived = false;
        while (!clipboardReceived)
        {
            var frame = await LanProtocol.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
            clipboardReceived = clipboard.TryAccept(frame, out var text) &&
                text == "Windows → Android • Unicode";
        }
        Require(clipboardReceived, "Windows clipboard transfer was not observed.");

        await LanProtocol.WriteAsync(
            stream,
            new ProtocolFrame(MessageKind.Ping),
            cancellationToken).ConfigureAwait(false);

        var pong = await LanProtocol.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        Require(pong.Kind == MessageKind.Pong, "Windows did not answer PING with PONG.");
        await LanProtocol.WriteAsync(
            stream,
            new ProtocolFrame(MessageKind.Goodbye),
            cancellationToken).ConfigureAwait(false);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
