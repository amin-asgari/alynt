using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace Alynt.Desktop.Services;

/// <summary>
/// Per-user startup registration. HKCU does not require elevation and works for
/// the unpackaged portable build as well as the later installer build.
/// </summary>
public static class StartupRegistrationService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Alynt";

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                return key?.GetValue(ValueName) is string value &&
                    !string.IsNullOrWhiteSpace(value);
            }
            catch (Exception error) when (
                error is SecurityException or UnauthorizedAccessException or IOException)
            {
                return false;
            }
        }
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException("Windows startup settings are unavailable.");
        if (!enabled)
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }

        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new InvalidOperationException("Alynt could not resolve its executable path.");
        }
        key.SetValue(ValueName, $"\"{executable}\" --background", RegistryValueKind.String);
    }
}
