namespace InputDeviceSharing.Protocol;

/// <summary>
/// プロトコルおよび既定パラメータの共通定数。
/// </summary>
public static class ProtocolConstants
{
    public const ushort ProtocolVersion = 1;
    public const int DefaultPort = 24850;

    public const int DefaultAudioSampleRate = 48_000;
    public const int DefaultAudioChannels = 1;
    public const int DefaultAudioBitsPerSample = 16;
    public const int DefaultAudioFrameDurationMs = 10;

    public const int DefaultAudioFrameSamples =
        DefaultAudioSampleRate * DefaultAudioFrameDurationMs / 1000;

    public const int DefaultAudioFrameBytes =
        DefaultAudioFrameSamples * DefaultAudioChannels * (DefaultAudioBitsPerSample / 8);

    public const int DefaultMaxClipboardBytes = 16 * 1024 * 1024;
    public const long DefaultMaxClipboardFileTotalBytes = 100L * 1024 * 1024;
    public const int DefaultClipboardChunkSize = 64 * 1024;
}
