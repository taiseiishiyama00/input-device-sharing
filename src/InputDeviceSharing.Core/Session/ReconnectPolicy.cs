namespace InputDeviceSharing.Core.Session;

/// <summary>
/// 自動再接続・常時待機のバックオフ計算ポリシー。
/// 接続成功やスリープ復帰時に即座にリセットされ、切断時は 1s → 2s → 3s → 5s（上限）で粘り強く再試行する。
/// </summary>
public sealed class ReconnectPolicy
{
    private static readonly TimeSpan[] DefaultDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(5),
    ];

    private readonly TimeSpan[] _delays;
    private int _attemptIndex;

    public ReconnectPolicy(IReadOnlyList<TimeSpan>? delays = null)
    {
        if (delays is null || delays.Count == 0)
        {
            _delays = DefaultDelays;
        }
        else
        {
            _delays = delays.ToArray();
        }
    }

    public int ConsecutiveFailures => Volatile.Read(ref _attemptIndex);

    public TimeSpan NextDelay()
    {
        int index = Interlocked.Increment(ref _attemptIndex) - 1;
        int clamped = Math.Clamp(index, 0, _delays.Length - 1);
        return _delays[clamped];
    }

    public void Reset() => Interlocked.Exchange(ref _attemptIndex, 0);
}
