using Microsoft.Win32;
using System.Runtime.InteropServices;
using Alynt.Desktop.Diagnostics;

namespace Alynt.Desktop.Services;

// The media source is installed once. Prepare the blank endpoint on connection. Only publish pixels after the phone opts in.
internal sealed class FoundationCamera : IDisposable
{
    private const string Source = @"SOFTWARE\Classes\CLSID\{8A332858-C89B-4FA9-AB95-90FDBE331D41}\InprocServer32";
    private readonly object _gate = new();
    private readonly SemaphoreSlim _transition = new(1,1);
    private nint _handle;
    private bool _enabled, _streaming, _disposed;
    public string? Status { get; private set; }
    public event Action? Changed;

    [DllImport("AlyntCameraHost")] private static extern int StartCamera(out nint host);
    [DllImport("AlyntCameraHost")] private static extern int CameraActive(nint host);
    [DllImport("AlyntCameraHost")] private static extern int WriteCamera(nint host, byte[] rgba, int bytes);
    [DllImport("AlyntCameraHost")] private static extern void StopCamera(nint host);

    [DllImport("AlyntCameraHost")] private static extern void ClearCamera(nint host);

    public void SetStreaming(bool value)
    {
        lock (_gate)
        {
            _streaming = value && !_disposed;
            if (!_streaming && _handle != 0) ClearCamera(_handle);
        }
    }

    public void SetEnabled(bool value)
    {
        lock (_gate)
        {
            if (_disposed || value == _enabled) return;
            _enabled = value;
            if (!value && _handle != 0) ClearCamera(_handle);
        }
        _ = Task.Run(Reconcile);
    }

    private void Reconcile()
    {
        _transition.Wait();
        try
        {
            bool enable;
            nint previous;
            lock (_gate)
            {
                enable = !_disposed && _enabled;
                if (enable && _handle != 0) return;
                previous = _handle;
                _handle = 0;
            }
            if (previous != 0) StopCamera(previous);
            Status = null;
            if (!enable || !OperatingSystem.IsWindowsVersionAtLeast(10,0,22000)) return;
            using var key = Registry.LocalMachine.OpenSubKey(Source);
            if (key?.GetValue(null) is not string path || !File.Exists(path)) return;
            var begin = Environment.TickCount64;
            var hr = StartCamera(out var host);
            StartupLog.Write($"Camera registration {Environment.TickCount64 - begin} ms, hr=0x{hr:X8}.");
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            lock (_gate)
            {
                if (!_disposed && _enabled)
                {
                    _handle = host;
                    Status = "Alynt Camera ready";
                    host = 0;
                }
            }
            if (host != 0) StopCamera(host);
        }
        catch (Exception ex)
        {
            Status = $"Alynt Camera error 0x{ex.HResult:X8}";
            StartupLog.WriteException("Media Foundation camera", ex);
        }
        finally
        {
            _transition.Release();
            Changed?.Invoke();
        }
    }

    public bool Active
    {
        get { lock (_gate) return _enabled && _streaming && _handle != 0 && CameraActive(_handle) != 0; }
    }

    public bool Write(byte[] data,int length)
    {
        lock (_gate) return _enabled && _streaming && _handle != 0 && WriteCamera(_handle,data,length) != 0;
    }

    public void Dispose()
    {
        lock (_gate) { _disposed=true; _enabled=false; }
        Reconcile();
    }
}
