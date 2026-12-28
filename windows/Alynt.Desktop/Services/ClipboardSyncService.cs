using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Alynt.Desktop.Services;

public sealed class ClipboardSyncService : IAsyncDisposable
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _pollTask;
    private uint _observedSequence;
    private int _enabled;
    private int _disposed;

    public ClipboardSyncService()
    {
        _observedSequence = GetClipboardSequenceNumber();
        _pollTask = Task.Run(() => PollAsync(_lifetime.Token));
    }

    public event Action<string>? LocalTextChanged;

    public void SetEnabled(bool enabled)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var value = enabled ? 1 : 0;
        if (Interlocked.Exchange(ref _enabled, value) == value)
        {
            return;
        }

        _observedSequence = GetClipboardSequenceNumber();
        if (enabled)
        {
            PublishCurrent();
        }
    }

    public void PublishCurrent()
    {
        if (Volatile.Read(ref _enabled) == 0 || !TryReadText(out var text))
        {
            return;
        }
        LocalTextChanged?.Invoke(text);
    }

    public bool ApplyRemoteText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!TryWriteText(text))
        {
            return false;
        }
        _observedSequence = GetClipboardSequenceNumber();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await _pollTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal lifetime shutdown.
        }
        _lifetime.Dispose();
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Volatile.Read(ref _enabled) == 0)
            {
                continue;
            }

            var sequence = GetClipboardSequenceNumber();
            if (sequence == 0 || sequence == _observedSequence)
            {
                continue;
            }
            _observedSequence = sequence;
            if (TryReadText(out var text))
            {
                LocalTextChanged?.Invoke(text);
            }
        }
    }

    private static bool TryReadText(out string text)
    {
        text = string.Empty;
        if (!TryOpenClipboard())
        {
            return false;
        }

        try
        {
            if (!IsClipboardFormatAvailable(CfUnicodeText))
            {
                return false;
            }
            var handle = GetClipboardData(CfUnicodeText);
            if (handle == IntPtr.Zero)
            {
                return false;
            }
            var pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero)
            {
                return false;
            }
            try
            {
                text = Marshal.PtrToStringUni(pointer) ?? string.Empty;
                return true;
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static bool TryWriteText(string text)
    {
        var bytes = Encoding.Unicode.GetBytes(text + '\0');
        var memory = GlobalAlloc(GmemMoveable, (nuint)bytes.Length);
        if (memory == IntPtr.Zero)
        {
            return false;
        }

        var transferred = false;
        try
        {
            var pointer = GlobalLock(memory);
            if (pointer == IntPtr.Zero)
            {
                return false;
            }
            try
            {
                Marshal.Copy(bytes, 0, pointer, bytes.Length);
            }
            finally
            {
                GlobalUnlock(memory);
            }

            if (!TryOpenClipboard())
            {
                return false;
            }
            try
            {
                if (!EmptyClipboard() || SetClipboardData(CfUnicodeText, memory) == IntPtr.Zero)
                {
                    return false;
                }
                transferred = true;
                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            if (!transferred)
            {
                GlobalFree(memory);
            }
        }
    }

    private static bool TryOpenClipboard()
    {
        // Clipboard owners such as browsers and Office can keep the Win32 clipboard
        // locked briefly after a copy. Retry long enough for the remote update to win
        // without requiring the user to copy the phone text a second time.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                return true;
            }
            Thread.Sleep(Math.Min(8 + (attempt * 2), 32));
        }
        return false;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr memory);
}
