using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Tests.Fakes;

internal sealed class FakeMediaSink : IMediaSink
{
    private readonly Lock _sync = new();
    private readonly List<byte[]> _writtenFrames = [];
    private int _openCount;
    private long _silenceFrameCount;
    private int _disposed;

    public FakeMediaSink(MediaFormat? format = null)
    {
        Format = format ?? new MediaFormat(
            MediaKind.Audio,
            CodecId.PcmS16Le,
            ProtocolConstants.DefaultAudioSampleRate,
            ProtocolConstants.DefaultAudioChannels,
            ProtocolConstants.DefaultAudioBitsPerSample);
    }

    public MediaFormat Format { get; }

    public int OpenCount => Volatile.Read(ref _openCount);

    public string? LastDeviceId { get; private set; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public long SilenceFrameCount => Interlocked.Read(ref _silenceFrameCount);

    public int WrittenFrameCount
    {
        get
        {
            lock (_sync)
            {
                return _writtenFrames.Count;
            }
        }
    }

    public int NonZeroWrittenFrameCount
    {
        get
        {
            lock (_sync)
            {
                var count = 0;
                for (var i = 0; i < _writtenFrames.Count; i++)
                {
                    if (ContainsNonZero(_writtenFrames[i]))
                    {
                        count++;
                    }
                }

                return count;
            }
        }
    }

    public Task OpenAsync(string deviceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastDeviceId = deviceId;
        Interlocked.Increment(ref _openCount);
        return Task.CompletedTask;
    }

    public void WriteFrame(ReadOnlySpan<byte> payload)
    {
        var copy = payload.ToArray();
        lock (_sync)
        {
            _writtenFrames.Add(copy);
        }
    }

    public void WriteSilence(int frameCount)
    {
        if (frameCount > 0)
        {
            Interlocked.Add(ref _silenceFrameCount, frameCount);
        }
    }

    public IReadOnlyList<byte[]> GetWrittenFrames()
    {
        lock (_sync)
        {
            return _writtenFrames.ToArray();
        }
    }

    public IReadOnlyList<byte[]> GetNonZeroWrittenFrames()
    {
        lock (_sync)
        {
            var result = new List<byte[]>();
            for (var i = 0; i < _writtenFrames.Count; i++)
            {
                if (ContainsNonZero(_writtenFrames[i]))
                {
                    result.Add(_writtenFrames[i]);
                }
            }

            return result;
        }
    }

    public void ClearRecordedOutput()
    {
        lock (_sync)
        {
            _writtenFrames.Clear();
        }

        Interlocked.Exchange(ref _silenceFrameCount, 0);
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    private static bool ContainsNonZero(byte[] data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] != 0)
            {
                return true;
            }
        }

        return false;
    }
}
