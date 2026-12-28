using System;
using System.IO;

namespace Alynt.Desktop.Diagnostics;

internal static class StartupLog
{
    private static readonly object Sync = new();
    private static readonly string LogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Alynt", "Alynt-startup.log");

    public static void Write(string message)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                if (new FileInfo(LogPath) is { Exists: true, Length: > 1048576 })
                    File.Move(LogPath, LogPath + ".old", true);
                File.AppendAllText(
                    LogPath,
                    $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Diagnostics must never become another startup failure.
        }
    }

    public static void WriteException(string stage, Exception exception) =>
        Write($"{stage}: {exception}");
}
