using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Abstractions;

public enum ClipboardContentKind : byte
{
    Text = 1,
    PngImage = 2,
    FileDropList = 3,
}

public sealed record ClipboardPayload(
    ClipboardContentKind Kind,
    ReadOnlyMemory<byte> Data,
    string Sha256Hex,
    IReadOnlyList<string>? FilePaths = null);

public interface IClipboardProvider : IDisposable
{
    event Action<ClipboardPayload>? ClipboardChanged;

    void Start();
    void Stop();
    Task<ClipboardPayload?> GetContentAsync(CancellationToken cancellationToken = default);
    Task SetContentAsync(ClipboardPayload payload, CancellationToken cancellationToken = default);
}

public readonly record struct MediaFormat(
    MediaKind Kind,
    CodecId CodecId,
    int SampleRate,
    int Channels,
    int BitsPerSample);

public readonly record struct MediaFrame(
    MediaFrameHeader Header,
    ReadOnlyMemory<byte> Payload);

public interface IMediaSource : IAsyncDisposable
{
    MediaFormat Format { get; }
    Task StartAsync(string? deviceId, CancellationToken cancellationToken);
    IAsyncEnumerable<MediaFrame> ReadFramesAsync(CancellationToken cancellationToken);
}

public interface IMediaSink : IAsyncDisposable
{
    MediaFormat Format { get; }
    Task OpenAsync(string deviceId, CancellationToken cancellationToken);
    void WriteFrame(ReadOnlySpan<byte> payload);
    void WriteSilence(int frameCount);
}

public interface IMediaCodec
{
    CodecId CodecId { get; }
    int Encode(ReadOnlySpan<byte> raw, Span<byte> destination);
    int Decode(ReadOnlySpan<byte> encoded, Span<byte> destination);
}
