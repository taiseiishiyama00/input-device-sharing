using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Audio;

/// <summary>
/// ジッターバッファから 1 フレーム取り出した結果。
/// </summary>
public enum AudioPopResult
{
    Frame = 0,
    PrimingSilence = 1,
    ConcealedPacketLoss = 2,
}

/// <summary>
/// 固定長 PCM フレーム向けのスレッドセーフなジッターバッファ。
/// プライミング・順序入れ替え吸収・欠損時無音補間・遅延膨張防止のオーバーフロートリムを行う。
/// </summary>
public sealed class AudioJitterBuffer
{
    public const int DefaultMaxConsecutiveEmptyUnderruns = 3;
    public const int DefaultLateDropResyncThreshold = 3;

    private readonly int _frameBytes;
    private readonly int _targetBufferFrames;
    private readonly int _maxBufferFrames;
    private readonly int _maxConsecutiveEmptyUnderruns;
    private readonly int _lateDropResyncThreshold;
    private readonly Lock _sync = new();
    private readonly Dictionary<uint, byte[]> _frames;
    private readonly Stack<byte[]> _freeSlots;

    private bool _primed;
    private uint _nextExpectedSeq;
    private int _consecutiveEmptyUnderruns;
    private int _consecutiveLateDrops;
    private long _concealedFramesCount;
    private long _droppedOverflowFramesCount;
    private long _resyncCount;

    public AudioJitterBuffer(
        int frameBytes = ProtocolConstants.DefaultAudioFrameBytes,
        int targetBufferFrames = 4,
        int maxBufferFrames = 16,
        int maxConsecutiveEmptyUnderruns = DefaultMaxConsecutiveEmptyUnderruns,
        int lateDropResyncThreshold = DefaultLateDropResyncThreshold)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetBufferFrames);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBufferFrames, targetBufferFrames);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConsecutiveEmptyUnderruns);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lateDropResyncThreshold);

        _frameBytes = frameBytes;
        _targetBufferFrames = targetBufferFrames;
        _maxBufferFrames = maxBufferFrames;
        _maxConsecutiveEmptyUnderruns = maxConsecutiveEmptyUnderruns;
        _lateDropResyncThreshold = lateDropResyncThreshold;
        _frames = new Dictionary<uint, byte[]>(maxBufferFrames + 2);
        _freeSlots = new Stack<byte[]>(maxBufferFrames + 2);
    }

    public int FrameBytes => _frameBytes;

    public int TargetBufferFrames => _targetBufferFrames;

    public int MaxBufferFrames => _maxBufferFrames;

    public int BufferedFrames
    {
        get
        {
            lock (_sync)
            {
                return _frames.Count;
            }
        }
    }

    public long ConcealedFramesCount => Interlocked.Read(ref _concealedFramesCount);

    public long DroppedOverflowFramesCount => Interlocked.Read(ref _droppedOverflowFramesCount);

    public long ResyncCount => Interlocked.Read(ref _resyncCount);

    public void Push(uint sequenceNumber, ReadOnlySpan<byte> pcmFrame)
    {
        if (pcmFrame.Length != _frameBytes)
        {
            throw new ArgumentException(
                $"PCM フレーム長は {_frameBytes} bytes である必要があります（受信: {pcmFrame.Length} bytes）。",
                nameof(pcmFrame));
        }

        lock (_sync)
        {
            if (_primed && CompareSeq(sequenceNumber, _nextExpectedSeq) < 0)
            {
                // バッファが空のまま遅着破棄が連続した場合は _nextExpectedSeq が到着列より先行して
                // 永久無音ロックに陥っているため、再プライミング状態へ戻して最新フレームから再同期する。
                if (_frames.Count == 0)
                {
                    _consecutiveLateDrops++;
                    if (_consecutiveLateDrops >= _lateDropResyncThreshold)
                    {
                        ResetToPrimingLocked();
                    }
                    else
                    {
                        return;
                    }
                }
                else
                {
                    return;
                }
            }

            if (_frames.ContainsKey(sequenceNumber))
            {
                return;
            }

            var slot = RentSlotLocked();
            pcmFrame.CopyTo(slot);
            _frames.Add(sequenceNumber, slot);
            _consecutiveLateDrops = 0;
            _consecutiveEmptyUnderruns = 0;

            if (_frames.Count > _maxBufferFrames)
            {
                TrimOverflowLocked();
            }
            else if (_primed)
            {
                // 大幅な欠損や送信側リセットでシーケンスが大きく前方へ飛んだ場合は、
                // 長時間の無音補間ループを避けて保持中の先頭フレームへ即座に追従させる。
                var minBufferedSeq = FindMinSequenceLocked();
                if (CompareSeq(minBufferedSeq, _nextExpectedSeq) > _maxBufferFrames)
                {
                    _nextExpectedSeq = minBufferedSeq;
                    Interlocked.Increment(ref _resyncCount);
                }
            }
        }
    }

    public AudioPopResult PopNextFrame(Span<byte> destination)
    {
        if (destination.Length < _frameBytes)
        {
            throw new ArgumentException(
                $"出力バッファ長（{destination.Length} bytes）がフレーム長（{_frameBytes} bytes）未満です。",
                nameof(destination));
        }

        var target = destination[.._frameBytes];

        lock (_sync)
        {
            if (!_primed)
            {
                if (_frames.Count < _targetBufferFrames)
                {
                    target.Clear();
                    return AudioPopResult.PrimingSilence;
                }

                _primed = true;
                _nextExpectedSeq = FindMinSequenceLocked();
                _consecutiveEmptyUnderruns = 0;
                _consecutiveLateDrops = 0;
            }

            if (_frames.Remove(_nextExpectedSeq, out var frame))
            {
                frame.AsSpan(0, _frameBytes).CopyTo(target);
                ReturnSlotLocked(frame);
                _nextExpectedSeq = unchecked(_nextExpectedSeq + 1);
                _consecutiveEmptyUnderruns = 0;
                _consecutiveLateDrops = 0;
                return AudioPopResult.Frame;
            }

            target.Clear();
            Interlocked.Increment(ref _concealedFramesCount);

            if (_frames.Count == 0)
            {
                _consecutiveEmptyUnderruns++;
                if (_consecutiveEmptyUnderruns >= _maxConsecutiveEmptyUnderruns)
                {
                    // 空のまま連続アンダーランした場合は _nextExpectedSeq を進め続けず再プライミングへ戻す。
                    ResetToPrimingLocked();
                    return AudioPopResult.ConcealedPacketLoss;
                }
            }
            else
            {
                _consecutiveEmptyUnderruns = 0;
            }

            _nextExpectedSeq = unchecked(_nextExpectedSeq + 1);
            return AudioPopResult.ConcealedPacketLoss;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            foreach (var frame in _frames.Values)
            {
                ReturnSlotLocked(frame);
            }

            _frames.Clear();
            _primed = false;
            _nextExpectedSeq = 0;
            _consecutiveEmptyUnderruns = 0;
            _consecutiveLateDrops = 0;
        }
    }

    private void ResetToPrimingLocked()
    {
        _primed = false;
        _nextExpectedSeq = 0;
        _consecutiveEmptyUnderruns = 0;
        _consecutiveLateDrops = 0;
        Interlocked.Increment(ref _resyncCount);
    }

    private void TrimOverflowLocked()
    {
        while (_frames.Count > _targetBufferFrames)
        {
            var oldestSeq = FindMinSequenceLocked();
            if (_frames.Remove(oldestSeq, out var frame))
            {
                ReturnSlotLocked(frame);
                Interlocked.Increment(ref _droppedOverflowFramesCount);
            }
        }

        if (_primed && _frames.Count > 0)
        {
            var oldestRemaining = FindMinSequenceLocked();
            if (CompareSeq(oldestRemaining, _nextExpectedSeq) > 0)
            {
                _nextExpectedSeq = oldestRemaining;
            }
        }
    }

    private uint FindMinSequenceLocked()
    {
        using var enumerator = _frames.Keys.GetEnumerator();
        enumerator.MoveNext();
        var min = enumerator.Current;
        while (enumerator.MoveNext())
        {
            var current = enumerator.Current;
            if (CompareSeq(current, min) < 0)
            {
                min = current;
            }
        }

        return min;
    }

    private byte[] RentSlotLocked()
    {
        return _freeSlots.Count > 0 ? _freeSlots.Pop() : new byte[_frameBytes];
    }

    private void ReturnSlotLocked(byte[] slot)
    {
        if (_freeSlots.Count < _maxBufferFrames + 2)
        {
            _freeSlots.Push(slot);
        }
    }

    private static int CompareSeq(uint a, uint b) => unchecked((int)(a - b));
}
