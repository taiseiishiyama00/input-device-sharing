using System.Diagnostics;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Core.Audio;

/// <summary>
/// 子 PC 側の音声フレーム受信・ジッターバッファリング・定周期プレイアウトを担う受信器。
/// 仮想マイク出力先は常時オープンし、非アクティブ時や無通信時は確実に無音フレームを送出する。
/// </summary>
public sealed class ClientAudioReceiver : IAsyncDisposable
{
    public static readonly TimeSpan DefaultPlayoutInterval =
        TimeSpan.FromMilliseconds(ProtocolConstants.DefaultAudioFrameDurationMs);

    public static readonly TimeSpan DefaultInactivitySilenceTimeout =
        TimeSpan.FromMilliseconds(250);

    private readonly IMediaTransport _mediaTransport;
    private readonly IMediaSink _mediaSink;
    private readonly IMediaCodec _codec;
    private readonly AudioJitterBuffer _jitterBuffer;
    private readonly TimeSpan _playoutInterval;
    private readonly TimeSpan _inactivitySilenceTimeout;
    private readonly Lock _sync = new();

    private bool _isGateActive;
    private long _lastPacketTimestampTicks;
    private long _receivedFramesCount;
    private long _silenceFramesCount;
    private long _sinkErrorCount;
    private long _receiveErrorCount;

    private CancellationTokenSource? _cts;
    private Task? _receiveLoopTask;
    private Task? _playoutLoopTask;
    private bool _started;
    private int _disposed;

    public ClientAudioReceiver(
        IMediaTransport mediaTransport,
        IMediaSink mediaSink,
        IMediaCodec codec,
        AudioJitterBuffer? jitterBuffer = null,
        TimeSpan? playoutInterval = null,
        TimeSpan? inactivitySilenceTimeout = null)
    {
        _mediaTransport = mediaTransport ?? throw new ArgumentNullException(nameof(mediaTransport));
        _mediaSink = mediaSink ?? throw new ArgumentNullException(nameof(mediaSink));
        _codec = codec ?? throw new ArgumentNullException(nameof(codec));
        _jitterBuffer = jitterBuffer ?? new AudioJitterBuffer();
        _playoutInterval = playoutInterval ?? DefaultPlayoutInterval;
        _inactivitySilenceTimeout = inactivitySilenceTimeout ?? DefaultInactivitySilenceTimeout;

        if (_playoutInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(playoutInterval), "プレイアウト間隔は正の値を指定してください。");
        }

        if (_inactivitySilenceTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(inactivitySilenceTimeout), "無通信タイムアウトは正の値を指定してください。");
        }
    }

    public bool IsGateActive
    {
        get
        {
            lock (_sync)
            {
                return _isGateActive;
            }
        }
    }

    public long ReceivedFramesCount => Interlocked.Read(ref _receivedFramesCount);

    public long ConcealedFramesCount => _jitterBuffer.ConcealedFramesCount;

    public long ResyncCount => _jitterBuffer.ResyncCount;

    public long SilenceFramesCount => Interlocked.Read(ref _silenceFramesCount);

    public long SinkErrorCount => Interlocked.Read(ref _sinkErrorCount);

    public long ReceiveErrorCount => Interlocked.Read(ref _receiveErrorCount);

    public event Action<bool>? GateStateChanged;

    public void HandleAudioGate(bool isActive)
    {
        bool changed;
        lock (_sync)
        {
            changed = _isGateActive != isActive;
            _isGateActive = isActive;

            if (!isActive)
            {
                _lastPacketTimestampTicks = 0;
                _jitterBuffer.Reset();
            }
        }

        if (changed)
        {
            GateStateChanged?.Invoke(isActive);
        }
    }

    public Task HandleControlMessageAsync(ProtocolMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();

        if (message is AudioGateMessage gate)
        {
            HandleAudioGate(gate.IsActive);
        }

        return Task.CompletedTask;
    }

    public async Task StartAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        CancellationTokenSource linkedCts;
        lock (_sync)
        {
            if (_started)
            {
                throw new InvalidOperationException("ClientAudioReceiver はすでに開始されています。");
            }

            _started = true;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _cts = linkedCts;
        }

        try
        {
            await _mediaSink.OpenAsync(deviceId, linkedCts.Token).ConfigureAwait(false);
        }
        catch
        {
            lock (_sync)
            {
                _started = false;
                _cts = null;
            }

            linkedCts.Dispose();
            throw;
        }

        var token = linkedCts.Token;
        _receiveLoopTask = Task.Run(() => RunReceiveLoopAsync(token), CancellationToken.None);
        _playoutLoopTask = Task.Run(() => RunPlayoutLoopAsync(token), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        HandleAudioGate(false);

        var cts = _cts;
        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        await AwaitBackgroundTaskSafeAsync(_receiveLoopTask).ConfigureAwait(false);
        await AwaitBackgroundTaskSafeAsync(_playoutLoopTask).ConfigureAwait(false);

        try
        {
            await _mediaSink.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        cts?.Dispose();
    }

    private async Task RunReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var decodeBuffer = new byte[_jitterBuffer.FrameBytes];

        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                await foreach (var packet in _mediaTransport.ReceiveFramesAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (packet.Header.MediaKind != MediaKind.Audio ||
                        packet.Header.CodecId != _codec.CodecId ||
                        packet.Payload.IsEmpty)
                    {
                        continue;
                    }

                    int decodedBytes;
                    try
                    {
                        decodedBytes = _codec.Decode(packet.Payload.Span, decodeBuffer);
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if (decodedBytes != _jitterBuffer.FrameBytes)
                    {
                        continue;
                    }

                    _jitterBuffer.Push(packet.Header.SequenceNumber, decodeBuffer.AsSpan(0, decodedBytes));

                    bool gateOpened;
                    lock (_sync)
                    {
                        _lastPacketTimestampTicks = Stopwatch.GetTimestamp();
                        gateOpened = !_isGateActive;
                        _isGateActive = true;
                    }

                    Interlocked.Increment(ref _receivedFramesCount);

                    if (gateOpened)
                    {
                        GateStateChanged?.Invoke(true);
                    }
                }

                // トランスポートが正常終了した場合は受信ループも終了する
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _receiveErrorCount);
                try
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task RunPlayoutLoopAsync(CancellationToken cancellationToken)
    {
        var playoutBuffer = new byte[_jitterBuffer.FrameBytes];
        using var timer = new PeriodicTimer(_playoutInterval);

        long playoutOriginTicks = Stopwatch.GetTimestamp();
        long emittedTickIndex = 0;

        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                // Windows 標準タイマー解像度 (15.625ms) 等で PeriodicTimer(10ms) の発火間隔が揺れても、
                // Stopwatch 経過時間から本来出力すべきフレーム数を算出し、早期発火による過剰消費（先行ドリフト）を防ぐ。
                TimeSpan elapsed = Stopwatch.GetElapsedTime(playoutOriginTicks);
                long targetTickIndex = elapsed.Ticks / _playoutInterval.Ticks;
                long due = targetTickIndex - emittedTickIndex;

                if (due <= 0)
                {
                    continue;
                }

                if (due > 6)
                {
                    // スリープ復帰等で大幅に経過した場合は現在時刻へ追いつかせ、古いバースト出力を避ける
                    emittedTickIndex = targetTickIndex - 1;
                    due = 1;
                }

                for (long i = 0; i < due; i++)
                {
                    emittedTickIndex++;
                    EmitSinglePlayoutTick(playoutBuffer);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
        }
    }

    private void EmitSinglePlayoutTick(byte[] playoutBuffer)
    {
        bool shouldPlayout;
        lock (_sync)
        {
            if (_isGateActive && _lastPacketTimestampTicks != 0)
            {
                if (Stopwatch.GetElapsedTime(_lastPacketTimestampTicks) <= _inactivitySilenceTimeout)
                {
                    shouldPlayout = true;
                }
                else
                {
                    shouldPlayout = false;
                    _lastPacketTimestampTicks = 0;
                    _jitterBuffer.Reset();
                }
            }
            else
            {
                shouldPlayout = false;
            }
        }

        try
        {
            if (shouldPlayout)
            {
                var result = _jitterBuffer.PopNextFrame(playoutBuffer);
                if (result == AudioPopResult.PrimingSilence)
                {
                    _mediaSink.WriteSilence(1);
                    Interlocked.Increment(ref _silenceFramesCount);
                }
                else
                {
                    _mediaSink.WriteFrame(playoutBuffer);
                }
            }
            else
            {
                _mediaSink.WriteSilence(1);
                Interlocked.Increment(ref _silenceFramesCount);
            }
        }
        catch (Exception)
        {
            // デバイス瞬断や再初期化中の一時エラーでプレイアウトループ自体を停止させない
            Interlocked.Increment(ref _sinkErrorCount);
        }
    }

    private static async Task AwaitBackgroundTaskSafeAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}
