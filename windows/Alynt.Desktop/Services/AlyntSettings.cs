namespace Alynt.Desktop.Services;

public sealed class AlyntSettings
{
    public string LastPhoneIp { get; set; } = string.Empty;
    public string AccessPhoneIp { get; set; } = string.Empty;
    public bool ScreenPermissionGranted { get; set; }
    public bool RemoteControlPermissionGranted { get; set; }
    public bool ClipboardEnabled { get; set; }
}
