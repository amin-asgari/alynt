using System;

namespace Alynt.Desktop.Models;

public enum FeatureId
{
    PhoneMicrophone,
    PhoneSpeaker,
    PhoneCamera,
    ScreenView,
    RemoteControl,
    ClipboardSync,
}

public static class FeatureIdExtensions
{
    public static string ToWireName(this FeatureId feature) => feature switch
    {
        FeatureId.PhoneMicrophone => "phone_mic",
        FeatureId.PhoneSpeaker => "phone_speaker",
        FeatureId.PhoneCamera => "phone_camera",
        FeatureId.ScreenView => "screen_view",
        FeatureId.RemoteControl => "remote_control",
        FeatureId.ClipboardSync => "clipboard_sync",
        _ => throw new ArgumentOutOfRangeException(nameof(feature)),
    };

    public static bool TryParseWireName(string value, out FeatureId feature)
    {
        feature = value switch
        {
            "phone_mic" => FeatureId.PhoneMicrophone,
            "phone_speaker" => FeatureId.PhoneSpeaker,
            "phone_camera" => FeatureId.PhoneCamera,
            "screen_view" => FeatureId.ScreenView,
            "remote_control" => FeatureId.RemoteControl,
            "clipboard_sync" => FeatureId.ClipboardSync,
            _ => default,
        };
        return value is "phone_mic" or "phone_speaker" or "phone_camera" or
            "screen_view" or "remote_control" or "clipboard_sync";
    }
}
