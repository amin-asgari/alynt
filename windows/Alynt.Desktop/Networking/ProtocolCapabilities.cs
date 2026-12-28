using System;
using System.Collections.Generic;

namespace Alynt.Desktop.Networking;

public static class ProtocolCapabilities
{
    public const string ClipboardTextV1 = "clipboard_text_v1";
    public const string ScreenMjpegV1 = "screen_mjpeg_v1";
    public const string SpeakerPcmV1 = "speaker_pcm_v1";
    public const string MicrophonePcmV1 = "mic_pcm_v1";
    public const string CameraJpegV1 = "camera_jpeg_v1";
    public const string MediaUdpV2 = "media_udp_v2";
    public const string Advertised =
        $"{ClipboardTextV1},{ScreenMjpegV1},{SpeakerPcmV1},{MicrophonePcmV1},{CameraJpegV1},{MediaUdpV2}";

    public static IReadOnlySet<string> Parse(string payload)
    {
        var fields = LanProtocol.ParseFields(payload);
        if (!fields.TryGetValue("caps", out var value) || string.IsNullOrWhiteSpace(value))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return new HashSet<string>(
            value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.Ordinal);
    }
}
