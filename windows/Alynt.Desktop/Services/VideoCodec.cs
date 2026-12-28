using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Alynt.Desktop.Diagnostics;
using Alynt.Desktop.Networking;

namespace Alynt.Desktop.Services;

internal sealed class VideoCodec : IDisposable
{
    private nint _handle;
    private readonly byte[] _encoded;
    private readonly int _width;
    private readonly int _height;
    [DllImport("AlyntVideo")] private static extern int Create(int encode, int width, int height, out nint handle);
    [DllImport("AlyntVideo")] private static extern void RequestKey(nint handle);
    public void RequestSync() => RequestKey(_handle);
    [DllImport("AlyntVideo")] private static extern void Destroy(nint handle);
    [DllImport("AlyntVideo")] private static extern int ProcessFrame(nint handle, nint src, int size, int stride,
        [Out] byte[]? dst, int capacity, out int key);
    [DllImport("AlyntVideo")] private static extern void Render(nint handle, [Out] byte[] destination, int w, int h, int unity);

    public static bool Available()
    {
        try { using var test = new VideoCodec(false, 1280, 720); return true; }
        catch (Exception ex) { StartupLog.WriteException("AVC unavailable", ex); return false; }
    }

    public VideoCodec(bool encode, int width, int height)
    {
        _width = width;
        _height = height;
        _encoded = encode ? new byte[width * height * 3] : [];
        Marshal.ThrowExceptionForHR(Create(encode ? 1 : 0, width, height, out _handle));
    }

    public byte[]? Encode(nint bgra, int stride, out bool key)
    {
        var length = ProcessFrame(_handle, bgra, 0, stride, _encoded, _encoded.Length, out var sync);
        Marshal.ThrowExceptionForHR(length);
        key = sync != 0;
        if (length == 0) return null;
        var packet = new byte[4 + length];
        BinaryPrimitives.WriteUInt16BigEndian(packet, (ushort)_width);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)_height);
        _encoded.AsSpan(0, length).CopyTo(packet.AsSpan(4));
        return packet;
    }

    public int Orientation { get; set; }

    public bool Decode(ReadOnlyMemory<byte> packet)
    {
        if (!MemoryMarshal.TryGetArray(packet, out var data)) return false;
        var pin = GCHandle.Alloc(data.Array!, GCHandleType.Pinned);
        try
        {
            var result = ProcessFrame(_handle, pin.AddrOfPinnedObject() + data.Offset + 4, packet.Length - 4, 0, null, 0, out _);
            Marshal.ThrowExceptionForHR(result);
            return result > 0;
        }
        finally { pin.Free(); }
    }

    public void RenderTo(byte[] pixels, int width, int height, bool unity)
    {
        if (pixels.Length < checked(width * height * 4)) throw new ArgumentException("Video buffer too small");
        Render(_handle, pixels, width, height, (unity ? 1 : 0) | (Orientation << 1));
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0) Destroy(handle);
    }
}

internal sealed class CameraReceiver : IAsyncDisposable
{
    private readonly Channel<(int Generation, MediaFrame Frame)> _frames = Channel.CreateBounded<(int, MediaFrame)>(
        new BoundedChannelOptions(4) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task _loop;
    private readonly UnityCaptureSink _camera;
    private readonly Action<VideoCodec> _preview;
    private readonly Action _failure;
    public Action? RequestSync { get; set; }
    private long _lastSync;
    private int _generation;
    public CameraReceiver(UnityCaptureSink camera, Action<VideoCodec> preview, Action failure)
    {
        _camera = camera;
        _preview = preview;
        _failure = failure;
        _loop = Task.Run(RunAsync);
    }

    public void Submit(MediaFrame frame) => _frames.Writer.TryWrite((Volatile.Read(ref _generation), frame));
    public void Reset()
    {
        var generation = Interlocked.Increment(ref _generation);
        _frames.Writer.TryWrite((generation, default));
    }

    private async Task RunAsync()
    {
        VideoCodec? codec = null;
        var width = 0;
        var height = 0;
        var last = 0;
        var waiting = true;
        byte[]? unity = null;
        try
        {
            int activeGeneration = -1;
            await foreach (var (generation, frame) in _frames.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (generation != Volatile.Read(ref _generation)) continue;
                if (generation != activeGeneration || frame.Payload.Length < 5)
                {
                    codec?.Dispose();
                    codec = null;
                    waiting = true;
                    activeGeneration = generation;
                    if (frame.Payload.Length < 5) continue;
                }
                var w = BinaryPrimitives.ReadUInt16BigEndian(frame.Payload.Span);
                var h = BinaryPrimitives.ReadUInt16BigEndian(frame.Payload.Span[2..]);
                if (w < 64 || w > 3840 || h < 64 || h > 2160 || w * 9 != h * 16) continue;
                var key = (frame.Flags & 8) != 0;
                if (frame.Sequence != last + 1 || w != width || h != height) waiting = true;
                last = frame.Sequence;
                if (!key && waiting)
                {
                    var now = Environment.TickCount64;
                    if (now - _lastSync > 200)
                    {
                        _lastSync = now;
                        RequestSync?.Invoke();
                    }
                    continue;
                }
                try
                {
                    if (codec == null || w != width || h != height)
                    {
                        codec?.Dispose();
                        codec = new VideoCodec(false, w, h);
                        width = w;
                        height = h;
                    }
                    waiting = false;
                    if (!codec.Decode(frame.Payload) || generation != Volatile.Read(ref _generation)) continue;
                    codec.Orientation = frame.Flags & 39;
                    _preview(codec);
                    if (!_camera.IsConsumerActive) continue;
                    unity ??= new byte[1920 * 1080 * 4];
                    codec.RenderTo(unity, 1920, 1080, true);
                    if (generation == Volatile.Read(ref _generation)) _camera.TryWriteRgba(unity, unity.Length);
                }
                catch (Exception e)
                {
                    StartupLog.WriteException("AVC decode failed", e);
                    codec?.Dispose();
                    codec = null;
                    waiting = true;
                    _failure();
                }
            }
        }
        finally { codec?.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        _frames.Writer.TryComplete();
        await _loop.ConfigureAwait(false);
    }
}
