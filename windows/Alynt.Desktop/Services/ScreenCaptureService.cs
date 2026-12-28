using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Alynt.Desktop.Services;

public sealed class ScreenCaptureService : IAsyncDisposable
{
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int SmCxCursor = 13;
    private const int SmCyCursor = 14;
    private const int ColorOnColor = 3;
    private const int Halftone = 4;
    private const uint SrcCopy = 0x00CC0020;
    private const int TargetFramesPerSecond = 60;
    private const int MaximumFrameWidth = 1920;
    private const long JpegQuality = 90L;
    private const uint CursorShowing = 0x00000001;
    private const uint DrawIconNormal = 0x0003;
    private static readonly ImageCodecInfo JpegEncoder = ImageCodecInfo.GetImageEncoders()
        .First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);

    private readonly object _gate = new();
    private CancellationTokenSource? _cancellation;
    private Task? _captureTask;

    public bool IsRunning
    {
        get
        {
            lock (_gate) return _captureTask is { IsCompleted: false };
        }
    }

    public void Start(
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> sendFrame,
        Func<ReadOnlyMemory<byte>, bool, CancellationToken, ValueTask>? sendAvc,
        Action<Exception>? onFailure = null)
    {
        ArgumentNullException.ThrowIfNull(sendFrame);
        lock (_gate)
        {
            if (_captureTask is { IsCompleted: false }) return;
            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            var cancellationToken = _cancellation.Token;
            _captureTask = Task.Run(async () =>
            {
                try
                {
                    await CaptureLoopAsync(sendFrame, sendAvc, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Normal stop.
                }
                catch (Exception error)
                {
                    onFailure?.Invoke(error);
                }
            }, CancellationToken.None);
        }
    }

    public async Task StopAsync()
    {
        Task? task;
        CancellationTokenSource? cancellation;
        lock (_gate)
        {
            task = _captureTask;
            cancellation = _cancellation;
            _captureTask = null;
            _cancellation = null;
        }
        if (cancellation is null) return;
        await cancellation.CancelAsync().ConfigureAwait(false);
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        cancellation.Dispose();
    }

    private int _forceKey;
    public void RequestSync() => Interlocked.Exchange(ref _forceKey, 1);

    private async Task CaptureLoopAsync(
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> sendJpeg,
        Func<ReadOnlyMemory<byte>, bool, CancellationToken, ValueTask>? sendAvc,
        CancellationToken token)
    {
        var interval = TimeSpan.FromSeconds(1d / TargetFramesPerSecond);
        var width = GetSystemMetrics(SmCxVirtualScreen);
        var height = GetSystemMetrics(SmCyVirtualScreen);
        if (width <= 0 || height <= 0) throw new InvalidOperationException("No desktop to capture.");
        var scale = Math.Min(1d, MaximumFrameWidth / (double)Math.Max(width, height));
        int w = Math.Max(2, (int)Math.Round(width * scale)) & ~1;
        int h = Math.Max(2, (int)Math.Round(height * scale)) & ~1;
        using var bitmap = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using var graphics = Graphics.FromImage(bitmap);
        using var output = new MemoryStream(192 * 1024);
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, JpegQuality);
        VideoCodec? codec = null;
        try
        {
            if (sendAvc != null)
            {
                try { codec = new VideoCodec(true, w, h); }
                catch (Exception e) { Diagnostics.StartupLog.WriteException("Screen encoder unavailable", e); }
            }
            while (!token.IsCancellationRequested)
            {
                var started = Stopwatch.GetTimestamp();
                Capture(graphics, w, h);
                if (codec != null)
                {
                    if (Interlocked.Exchange(ref _forceKey, 0) != 0) codec.RequestSync();
                    bool key = false;
                    byte[]? packet = null;
                    var bits = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                    try { packet = codec.Encode(bits.Scan0, bits.Stride, out key); }
                    catch (Exception e)
                    {
                        Diagnostics.StartupLog.WriteException("Screen encoder switched to JPEG", e);
                        codec.Dispose();
                        codec = null;
                    }
                    finally { bitmap.UnlockBits(bits); }
                    if (packet != null) await sendAvc!(packet, key, token).ConfigureAwait(false);
                }
                if (codec == null)
                {
                    output.SetLength(0);
                    bitmap.Save(output, JpegEncoder, parameters);
                    await sendJpeg(output.GetBuffer().AsMemory(0, (int)output.Length), token).ConfigureAwait(false);
                }
                var remaining = interval - Stopwatch.GetElapsedTime(started);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token).ConfigureAwait(false);
            }
        }
        finally { codec?.Dispose(); }
    }

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);

    private static void Capture(Graphics graphics, int w, int h)
    {
        int x = GetSystemMetrics(SmXVirtualScreen), y = GetSystemMetrics(SmYVirtualScreen);
        int width = GetSystemMetrics(SmCxVirtualScreen), height = GetSystemMetrics(SmCyVirtualScreen);
        var dc = graphics.GetHdc();
        var source = GetDC(IntPtr.Zero);
        try
        {
            // CAPTUREBLT can hide/restore the system pointer on every capture.
            // Draw the pointer only into our off-screen bitmap.
            _ = SetStretchBltMode(dc, width > w ? Halftone : ColorOnColor);
            if (width > w) _ = SetBrushOrgEx(dc, 0, 0, IntPtr.Zero);
            if (source == IntPtr.Zero || width <= 0 || height <= 0 ||
                !StretchBlt(dc, 0, 0, w, h, source, x, y, width, height, SrcCopy))
                throw new InvalidOperationException("Windows screen capture failed.");
            DrawCursor(dc, x, y, width, height, w, h);
        }
        finally
        {
            if (source != IntPtr.Zero) _ = ReleaseDC(IntPtr.Zero, source);
            graphics.ReleaseHdc(dc);
        }
    }

    private static void DrawCursor(
        IntPtr targetDc,
        int sourceX,
        int sourceY,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight)
    {
        var cursorInfo = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref cursorInfo) ||
            (cursorInfo.Flags & CursorShowing) == 0 ||
            cursorInfo.Cursor == IntPtr.Zero)
        {
            return;
        }

        var iconInfo = default(IconInfo);
        try
        {
            _ = GetIconInfo(cursorInfo.Cursor, out iconInfo);
            var scaleX = targetWidth / (double)sourceWidth;
            var scaleY = targetHeight / (double)sourceHeight;
            var x = (int)Math.Round(
                (cursorInfo.ScreenPosition.X - sourceX - iconInfo.HotspotX) * scaleX);
            var y = (int)Math.Round(
                (cursorInfo.ScreenPosition.Y - sourceY - iconInfo.HotspotY) * scaleY);
            var width = Math.Max(1, (int)Math.Round(GetSystemMetrics(SmCxCursor) * scaleX));
            var height = Math.Max(1, (int)Math.Round(GetSystemMetrics(SmCyCursor) * scaleY));
            _ = DrawIconEx(
                targetDc,
                x,
                y,
                cursorInfo.Cursor,
                width,
                height,
                0,
                IntPtr.Zero,
                DrawIconNormal);
        }
        finally
        {
            if (iconInfo.MaskBitmap != IntPtr.Zero) _ = DeleteObject(iconInfo.MaskBitmap);
            if (iconInfo.ColorBitmap != IntPtr.Zero) _ = DeleteObject(iconInfo.ColorBitmap);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr value);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr dc, int mode);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(
        IntPtr targetDc,
        int targetX,
        int targetY,
        int targetWidth,
        int targetHeight,
        IntPtr sourceDc,
        int sourceX,
        int sourceY,
        int sourceWidth,
        int sourceHeight,
        uint operation);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CursorInfo cursorInfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr icon, out IconInfo iconInfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(
        IntPtr dc,
        int x,
        int y,
        IntPtr icon,
        int width,
        int height,
        uint frame,
        IntPtr brush,
        uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public uint Flags;
        public IntPtr Cursor;
        public Point ScreenPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool IsIcon;
        public uint HotspotX;
        public uint HotspotY;
        public IntPtr MaskBitmap;
        public IntPtr ColorBitmap;
    }
}
