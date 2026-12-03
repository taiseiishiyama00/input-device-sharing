using System.Runtime.CompilerServices;
using System.Threading.Channels;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Tests.Fakes;

internal sealed class FakeMediaSource : IMediaSource
{
    private readonly Channel<MediaFrame> _frames = Channel.CreateUnbounded<MediaFrame>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

    private int _startCount;
    private int _disposed;
    private uint _nextSeq;

    public FakeMediaSource(MediaFormat? format = null)
    {
        Format = format ?? new MediaFormat(
            MediaKind.Audio,
            CodecId.PcmS16Le,
            ProtocolConstants.DefaultAudioSampleRate,
            ProtocolConstants.DefaultAudioChannels,
            ProtocolConstants.DefaultAudioBitsPerSample);
    }

    public MediaFormat Format { get; }

    public int StartCount => Volatile.Read(ref _startCount);

    public string? LastDeviceId { get; private set; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public Task StartAsync(string? deviceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastDeviceId = deviceId;
        Interlocked.Increment(ref _startCount);
        return Task.CompletedTask;
    }

    public void PushFrame(byte[] payload, uint? sequenceNumber = null, long timestampMicroseconds = 0, byte flags = 0)
    {
        var seq = sequenceNumber ?? unchecked(++_nextSeq);
        var header = new MediaFrameHeader(
            SessionId: 0,
            StreamId: 1,
            MediaKind: Format.Kind,
            CodecId: Format.CodecId,
            Flags: flags,
            SequenceNumber: seq,
            TimestampMicroseconds: timestampMicroseconds);
        _frames.Writer.TryWrite(new MediaFrame(header, payload));
    }

    public void PushPatternFrame(byte patternByte, int frameBytes = ProtocolConstants.DefaultAudioFrameBytes)
    {
        var payload = new byte[frameBytes];
        Array.Fill(payload, patternByte);
        PushFrame(payload);
    }

    public void Complete()
    {
        _frames.Writer.TryComplete();
    }

    public async IAsyncEnumerable<MediaFrame> ReadFramesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var frame in _frames.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return frame;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _frames.Writer.TryComplete();
        }

        return ValueTask.CompletedTask;
    }
}
