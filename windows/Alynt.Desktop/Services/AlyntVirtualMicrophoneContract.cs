namespace Alynt.Desktop.Services;

/// <summary>
/// Stable user/kernel contract for the Alynt v1 virtual microphone.
/// App, UI, transport, and Android versions may change without changing this
/// contract. Increment ContractVersion only for a breaking driver ABI change.
/// </summary>
public static class AlyntVirtualMicrophoneContract
{
    public const string HardwareId = @"ROOT\ALYNTVIRTUALMIC";
    public const string DevicePath = @"\\.\AlyntVirtualMic";
    public const uint PacketMagic = 0x4D564C41; // "ALVM", little endian.
    public const ushort ContractVersion = 1;
    public const ushort HeaderBytes = 24;
    public const int SampleRate = 48_000;
    public const ushort Channels = 1;
    public const ushort BitsPerSample = 16;
    public static readonly Version DriverLine = new(1, 0, 0, 0);
}
