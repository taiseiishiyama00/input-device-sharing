using System.Buffers.Binary;
using System.Security.Cryptography;

namespace InputDeviceSharing.Transport;

/// <summary>
/// AES-256-GCM によるフレーム単位の暗号化・復号・リプレイ防止を担う暗号器。
/// ワイヤフォーマット: [FrameLength:4B BE][NonceSeq:8B BE][Ciphertext][Tag:16B]
/// </summary>
public sealed class AesGcmFrameCipher : IDisposable
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int LengthPrefixSize = 4;
    public const int SequenceSize = 8;
    public const int MinFrameBodyLength = SequenceSize + TagSize;
    public const int FrameOverhead = LengthPrefixSize + SequenceSize + TagSize;
    public const int DefaultMaxFrameLength = 20 * 1024 * 1024;

    public const uint ClientToServerDirection = 0x43325331; // "C2S1"
    public const uint ServerToClientDirection = 0x53324331; // "S2C1"

    private readonly AesGcm _sendGcm;
    private readonly AesGcm _receiveGcm;
    private readonly uint _sendDirectionPrefix;
    private readonly uint _receiveDirectionPrefix;

    private ulong _nextSendSequence = 1;
    private ulong _lastReceivedSequence;
    private bool _disposed;

    public int MaxFrameLength { get; }

    public AesGcmFrameCipher(
        ReadOnlySpan<byte> sendKey,
        ReadOnlySpan<byte> receiveKey,
        uint sendDirectionPrefix,
        uint receiveDirectionPrefix,
        int maxFrameLength = DefaultMaxFrameLength)
    {
        if (sendKey.Length != KeySize)
        {
            throw new ArgumentException($"AES-256 送信鍵は {KeySize} バイトである必要があります。", nameof(sendKey));
        }

        if (receiveKey.Length != KeySize)
        {
            throw new ArgumentException($"AES-256 受信鍵は {KeySize} バイトである必要があります。", nameof(receiveKey));
        }

        if (maxFrameLength < MinFrameBodyLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxFrameLength),
                $"MaxFrameLength は {MinFrameBodyLength} 以上である必要があります。");
        }

        _sendDirectionPrefix = sendDirectionPrefix;
        _receiveDirectionPrefix = receiveDirectionPrefix;
        MaxFrameLength = maxFrameLength;

        _sendGcm = new AesGcm(sendKey, TagSize);
        try
        {
            _receiveGcm = new AesGcm(receiveKey, TagSize);
        }
        catch
        {
            _sendGcm.Dispose();
            throw;
        }
    }

    public static int GetEncryptedFrameLength(int plaintextLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plaintextLength);
        return checked(FrameOverhead + plaintextLength);
    }

    public static int GetPlaintextLengthFromFrameBody(int frameBodyLength)
    {
        if (frameBodyLength < MinFrameBodyLength)
        {
            throw new CryptographicException($"フレーム本文長が最小サイズ未満です: {frameBodyLength}");
        }

        return frameBodyLength - MinFrameBodyLength;
    }

    public byte[] EncryptFrame(ReadOnlySpan<byte> plaintext)
    {
        var buffer = new byte[GetEncryptedFrameLength(plaintext.Length)];
        EncryptFrame(plaintext, buffer);
        return buffer;
    }

    public int EncryptFrame(ReadOnlySpan<byte> plaintext, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var bodyLength = checked(MinFrameBodyLength + plaintext.Length);
        if (bodyLength > MaxFrameLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(plaintext),
                $"フレームサイズが上限 ({MaxFrameLength}B) を超えています: {bodyLength}B");
        }

        var totalLength = checked(LengthPrefixSize + bodyLength);
        if (destination.Length < totalLength)
        {
            throw new ArgumentException(
                $"出力バッファが不足しています。必要={totalLength}B, 指定={destination.Length}B",
                nameof(destination));
        }

        if (_nextSendSequence == ulong.MaxValue)
        {
            throw new CryptographicException("送信シーケンス番号が上限に達しました。セッションの再鍵交換が必要です。");
        }

        var sequence = _nextSendSequence++;

        Span<byte> nonceAndAad = stackalloc byte[NonceSize];
        BuildNonceAndAad(_sendDirectionPrefix, sequence, nonceAndAad);

        BinaryPrimitives.WriteInt32BigEndian(destination.Slice(0, LengthPrefixSize), bodyLength);
        BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(LengthPrefixSize, SequenceSize), sequence);

        var ciphertext = destination.Slice(LengthPrefixSize + SequenceSize, plaintext.Length);
        var tag = destination.Slice(LengthPrefixSize + SequenceSize + plaintext.Length, TagSize);

        _sendGcm.Encrypt(nonceAndAad, plaintext, ciphertext, tag, nonceAndAad);
        return totalLength;
    }

    public byte[] DecryptFrame(ReadOnlySpan<byte> frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (frame.Length < LengthPrefixSize)
        {
            throw new CryptographicException("暗号フレームの長さプレフィックスが不足しています。");
        }

        var bodyLength = BinaryPrimitives.ReadInt32BigEndian(frame.Slice(0, LengthPrefixSize));
        ValidateFrameBodyLength(bodyLength);

        if (frame.Length != LengthPrefixSize + bodyLength)
        {
            throw new CryptographicException(
                $"暗号フレーム長がヘッダ値と一致しません。ヘッダ={bodyLength}B, 実ボディ={frame.Length - LengthPrefixSize}B");
        }

        var plaintext = new byte[bodyLength - MinFrameBodyLength];
        DecryptFrameBody(frame.Slice(LengthPrefixSize), plaintext);
        return plaintext;
    }

    public int DecryptFrame(ReadOnlySpan<byte> frame, Span<byte> plaintextDestination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (frame.Length < LengthPrefixSize)
        {
            throw new CryptographicException("暗号フレームの長さプレフィックスが不足しています。");
        }

        var bodyLength = BinaryPrimitives.ReadInt32BigEndian(frame.Slice(0, LengthPrefixSize));
        ValidateFrameBodyLength(bodyLength);

        if (frame.Length != LengthPrefixSize + bodyLength)
        {
            throw new CryptographicException(
                $"暗号フレーム長がヘッダ値と一致しません。ヘッダ={bodyLength}B, 実ボディ={frame.Length - LengthPrefixSize}B");
        }

        return DecryptFrameBody(frame.Slice(LengthPrefixSize), plaintextDestination);
    }

    public int DecryptFrameBody(ReadOnlySpan<byte> frameBody, Span<byte> plaintextDestination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ValidateFrameBodyLength(frameBody.Length);

        var plaintextLength = frameBody.Length - MinFrameBodyLength;
        if (plaintextDestination.Length < plaintextLength)
        {
            throw new ArgumentException(
                $"復号先バッファが不足しています。必要={plaintextLength}B, 指定={plaintextDestination.Length}B",
                nameof(plaintextDestination));
        }

        var sequence = BinaryPrimitives.ReadUInt64BigEndian(frameBody.Slice(0, SequenceSize));
        if (sequence <= _lastReceivedSequence)
        {
            throw new CryptographicException(
                $"リプレイまたは順不同フレームを検知しました。受信={sequence}, 最終受理={_lastReceivedSequence}");
        }

        Span<byte> nonceAndAad = stackalloc byte[NonceSize];
        BuildNonceAndAad(_receiveDirectionPrefix, sequence, nonceAndAad);

        var ciphertext = frameBody.Slice(SequenceSize, plaintextLength);
        var tag = frameBody.Slice(SequenceSize + plaintextLength, TagSize);

        _receiveGcm.Decrypt(nonceAndAad, ciphertext, tag, plaintextDestination.Slice(0, plaintextLength), nonceAndAad);

        // 認証成功後にのみ最終シーケンスを更新する（偽造フレームによるシーケンス汚染を防止）
        _lastReceivedSequence = sequence;
        return plaintextLength;
    }

    public void ValidateFrameBodyLength(int bodyLength)
    {
        if (bodyLength < MinFrameBodyLength || bodyLength > MaxFrameLength)
        {
            throw new CryptographicException(
                $"フレーム長が許容範囲外です: {bodyLength}B (許容={MinFrameBodyLength}..{MaxFrameLength}B)");
        }
    }

    private static void BuildNonceAndAad(uint directionPrefix, ulong sequence, Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(0, 4), directionPrefix);
        BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(4, 8), sequence);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _sendGcm.Dispose();
        _receiveGcm.Dispose();
    }
}
