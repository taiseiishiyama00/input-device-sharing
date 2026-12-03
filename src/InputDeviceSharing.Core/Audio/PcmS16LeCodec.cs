using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Audio;

/// <summary>
/// 無圧縮 16-bit リトルエンディアン PCM（48 kHz / mono / 10 ms 既定）コーデック。
/// ホットパスでのヒープ割り当てを避け、Span コピーのみで変換を行う。
/// </summary>
public sealed class PcmS16LeCodec : IMediaCodec
{
    public CodecId CodecId => CodecId.PcmS16Le;

    public int Encode(ReadOnlySpan<byte> raw, Span<byte> destination)
    {
        if (destination.Length < raw.Length)
        {
            throw new ArgumentException(
                $"出力バッファ長（{destination.Length} bytes）が入力 PCM 長（{raw.Length} bytes）未満です。",
                nameof(destination));
        }

        raw.CopyTo(destination);
        return raw.Length;
    }

    public int Decode(ReadOnlySpan<byte> encoded, Span<byte> destination)
    {
        if (destination.Length < encoded.Length)
        {
            throw new ArgumentException(
                $"出力バッファ長（{destination.Length} bytes）が入力エンコード長（{encoded.Length} bytes）未満です。",
                nameof(destination));
        }

        encoded.CopyTo(destination);
        return encoded.Length;
    }
}
