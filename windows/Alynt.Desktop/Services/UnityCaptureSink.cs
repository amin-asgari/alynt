using System;
using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace Alynt.Desktop.Services;

/// <summary>
/// Writes RGBA frames to Unity Capture's documented shared-memory transport.
/// Unity and OBS are not required; only the MIT-licensed DirectShow filter must
/// be registered. The sink is demand-driven and does no JPEG work until a
/// virtual-camera consumer has opened the filter.
/// </summary>
public sealed class UnityCaptureSink : IDisposable
{
    private const string MutexName = "UnityCapture_Mutx";
    private const string WantEventName = "UnityCapture_Want";
    private const string SentEventName = "UnityCapture_Sent";
    private const string MappingName = "UnityCapture_Data";
    private const int HeaderBytes = 32;
    private const int FormatUint8 = 0;
    private const int ResizeLinear = 1;
    private const int MirrorDisabled = 0;
    private const int ConsumerTimeoutMilliseconds = 1_000;
    private const int OutputWidth = 1920;
    private const int OutputHeight = 1080;
    private readonly object _gate = new();
    private Mutex? _mutex;
    private EventWaitHandle? _wantFrame;
    private EventWaitHandle? _sentFrame;
    private MemoryMappedFile? _mapping;
    private MemoryMappedViewAccessor? _view;
    private bool _disposed;
    private bool? _installed;
    internal readonly FoundationCamera Foundation = new();
    private long _nextConnectAttempt;

    public bool IsInstalled
    {
        get
        {
            lock (_gate) return _installed ??= DetectInstallation();
        }
    }

    public bool IsConsumerActive
    {
        get
        {
            lock (_gate) return !_disposed && (Foundation.Active || EnsureConnectedLocked());
        }
    }

    public bool TryWriteJpeg(ReadOnlyMemory<byte> jpeg, int rotation, bool fit = true)
    {
        if (jpeg.Length < 4) return false;
        lock (_gate)
        {
            if (_disposed || (!Foundation.Active && !EnsureConnectedLocked())) return false;
        }

        try
        {
            using var input = new MemoryStream(jpeg.ToArray(), writable: false);
            using var decoded = new Bitmap(input);
            if (rotation != 0)
            {
                decoded.RotateFlip(rotation switch
                {
                    90 => RotateFlipType.Rotate90FlipNone,
                    180 => RotateFlipType.Rotate180FlipNone,
                    270 => RotateFlipType.Rotate270FlipNone,
                    _ => RotateFlipType.RotateNoneFlipNone,
                });
            }
            // DirectShow consumers negotiate their own output format. Fit the
            // oriented frame inside a widescreen canvas before Unity scales it.
            var xScale = (double)OutputWidth / decoded.Width;
            var yScale = (double)OutputHeight / decoded.Height;
            var scale = fit ? Math.Min(xScale, yScale) : Math.Max(xScale, yScale);
            var width = (int)Math.Round(decoded.Width * scale);
            var height = (int)Math.Round(decoded.Height * scale);
            using var rgbaBitmap = new Bitmap(OutputWidth, OutputHeight, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(rgbaBitmap))
            {
                graphics.Clear(Color.Black);
                graphics.DrawImage(decoded, (OutputWidth - width) / 2, (OutputHeight - height) / 2, width, height);
            }
            var rectangle = new Rectangle(0, 0, rgbaBitmap.Width, rgbaBitmap.Height);
            var data = rgbaBitmap.LockBits(rectangle, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            const int rowBytes = OutputWidth * 4;
            const int frameBytes = rowBytes * OutputHeight;
            var rgba = ArrayPool<byte>.Shared.Rent(frameBytes);
            try
            {
                for (var y = 0; y < OutputHeight; y++)
                {
                    // This DirectShow filter advertises bottom-up RGB frames.
                    var sourceY = OutputHeight - 1 - y;
                    var destination = y * rowBytes;
                    Marshal.Copy(data.Scan0 + sourceY * data.Stride, rgba, destination, rowBytes);
                    for (var pixel = destination; pixel < destination + rowBytes; pixel += 4)
                    {
                        (rgba[pixel], rgba[pixel + 2]) = (rgba[pixel + 2], rgba[pixel]);
                    }
                }
                return TryWriteRgba(rgba, frameBytes);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rgba);
                rgbaBitmap.UnlockBits(data);
            }
        }
        catch (Exception error) when (error is ArgumentException or ExternalException or IOException)
        {
            return false;
        }
    }

    internal bool TryWriteRgba(byte[] rgba, int frameBytes)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            var sent = Foundation.Write(rgba,frameBytes);
            if (!EnsureConnectedLocked() || _view is null || _mutex is null || _sentFrame is null)
            {
                return sent;
            }
            var acquired = false;
            try
            {
                try { acquired = _mutex.WaitOne(millisecondsTimeout: 4); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) return false;
                var maximumBytes = _view.ReadUInt32(0);
                if (frameBytes > maximumBytes) return false;
                _view.Write(4, OutputWidth);
                _view.Write(8, OutputHeight);
                _view.Write(12, OutputWidth); // Unity Capture stores stride in pixels.
                _view.Write(16, FormatUint8);
                _view.Write(20, ResizeLinear);
                _view.Write(24, MirrorDisabled);
                _view.Write(28, ConsumerTimeoutMilliseconds);
                _view.WriteArray(HeaderBytes, rgba, 0, frameBytes);
                _sentFrame.Set();
                _ = _wantFrame?.WaitOne(0);
                return true;
            }
            catch (Exception error) when (
                error is IOException or ObjectDisposedException or WaitHandleCannotBeOpenedException)
            {
                DisconnectLocked();
                return false;
            }
            finally
            {
                if (acquired)
                {
                    try { _mutex?.ReleaseMutex(); }
                    catch (ApplicationException) { }
                }
            }
        }
    }

    private bool EnsureConnectedLocked()
    {
        if (_view is not null) return true;
        var now = Environment.TickCount64;
        if (now < _nextConnectAttempt) return false;
        _nextConnectAttempt = now + 250;
        try
        {
            // The producer creates Want. The filter waits for it before it
            // creates Sent and the shared image buffer.
            _wantFrame ??= new EventWaitHandle(false, EventResetMode.AutoReset, WantEventName);
            _mutex = Mutex.OpenExisting(MutexName);
            _sentFrame = EventWaitHandle.OpenExisting(SentEventName);
            _mapping = MemoryMappedFile.OpenExisting(MappingName, MemoryMappedFileRights.ReadWrite);
            _view = _mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            return true;
        }
        catch (Exception error) when (
            error is WaitHandleCannotBeOpenedException or FileNotFoundException or IOException or
            UnauthorizedAccessException)
        {
            DisconnectLocked(keepProducerEvent: true);
            return false;
        }
    }

    private static bool DetectInstallation()
    {
        try
        {
            using var filter = Registry.ClassesRoot.OpenSubKey(@"CLSID\{5C2CD55C-92AD-4999-8666-912BD3E70010}\InprocServer32");
            if (filter?.GetValue(null) is string path) return File.Exists(path);
        }
        catch (Exception error) when (error is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return false;
    }

    private void DisconnectLocked(bool keepProducerEvent = false)
    {
        _view?.Dispose();
        _mapping?.Dispose();
        _sentFrame?.Dispose();
        if (!keepProducerEvent)
        {
            _wantFrame?.Dispose();
            _wantFrame = null;
        }
        _mutex?.Dispose();
        _view = null;
        _mapping = null;
        _sentFrame = null;
        _mutex = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            DisconnectLocked();
        }
        Foundation.Dispose();
    }
}
