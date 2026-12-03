namespace InputDeviceSharing.Transport;

/// <summary>
/// UDP メディアストリーム向けの 64 パケット・スライディングウィンドウによるリプレイ検知器。
/// <see cref="CanAccept"/> で認証前の事前判定を行い、AES-GCM 復号・認証成功後にのみ
/// <see cref="TryRecord"/> を呼び出すことで、偽造パケットによるウィンドウ汚染を防ぐ。
/// </summary>
public sealed class UdpReplayWindow
{
    public const int WindowSize = 64;

    private readonly Lock _sync = new();
    private bool _initialized;
    private uint _highestSequence;
    private ulong _bitmap;

    /// <summary>
    /// 指定されたシーケンス番号を受理可能かを状態変更なしで判定する。
    /// </summary>
    public bool CanAccept(uint sequenceNumber)
    {
        lock (_sync)
        {
            if (!_initialized)
            {
                return true;
            }

            if (sequenceNumber > _highestSequence)
            {
                return true;
            }

            var diff = _highestSequence - sequenceNumber;
            if (diff >= WindowSize)
            {
                return false;
            }

            var mask = 1UL << (int)diff;
            return (_bitmap & mask) == 0;
        }
    }

    /// <summary>
    /// 認証済みパケットのシーケンス番号をウィンドウへ記録する。
    /// 重複またはウィンドウ下限より古い場合は記録せず <see langword="false"/> を返す。
    /// </summary>
    public bool TryRecord(uint sequenceNumber)
    {
        lock (_sync)
        {
            if (!_initialized)
            {
                _initialized = true;
                _highestSequence = sequenceNumber;
                _bitmap = 1UL;
                return true;
            }

            if (sequenceNumber > _highestSequence)
            {
                var diff = (ulong)sequenceNumber - _highestSequence;
                _bitmap = diff >= WindowSize
                    ? 1UL
                    : (_bitmap << (int)diff) | 1UL;
                _highestSequence = sequenceNumber;
                return true;
            }

            var behind = _highestSequence - sequenceNumber;
            if (behind >= WindowSize)
            {
                return false;
            }

            var mask = 1UL << (int)behind;
            if ((_bitmap & mask) != 0)
            {
                return false;
            }

            _bitmap |= mask;
            return true;
        }
    }
}
