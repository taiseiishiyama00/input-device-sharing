using System.Buffers.Binary;
using System.Security.Cryptography;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Transport;

/// <summary>
/// UDP メディアパケット単位の AES-256-GCM 暗号化・復号・ストリーム別リプレイ防止を担う暗号器。
/// ワイヤフォーマット: [MediaFrameHeader: 20B BE][Ciphertext][AuthTag: 16B]
/// Nonce (12B): [SessionId: 4B BE][StreamId: 1B][MediaKind: 1B][Flags: 1B][0x00: 1B][SeqNo: 4B BE]
/// AAD (20B): シリアライズ済み MediaFrameHeader 全体
/// </summary>
public sealed class AesGcmMediaPacketCipher : IDisposable
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int HeaderSize = MediaFrameHeaderCodec.HeaderSize;
    public const int PacketOverhead = HeaderSize + TagSize;
    public const int DefaultMaxPayloadBytes = 60_000;

    private readonly Lock _encryptLock = new();
    private readonly Lock _decryptLock = new();
    private readonly AesGcm _encryptGcm;
    private readonly AesGcm _decryptGcm;
    private readonly UdpReplayWindow?[] _replayWindows = new UdpReplayWindow?[byte.MaxValue + 1];
    private int _disposed;

    public uint ExpectedSessionId { get; }
    public int MaxPayloadBytes { get; }

    public AesGcmMediaPacketCipher(
        uint expectedSessionId,
        ReadOnlySpan<byte> udpMediaKey,
        int maxPayloadBytes = DefaultMaxPayloadBytes)
    {
        if (udpMediaKey.Length != KeySize)
        {
            throw new ArgumentException($"AES-256 UDP メディア鍵は {KeySize} バイトである必要があります。", nameof(udpMediaKey));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(maxPayloadBytes);

        ExpectedSessionId = expectedSessionId;
        MaxPayloadBytes = maxPayloadBytes;

        _encryptGcm = new AesGcm(udpMediaKey, TagSize);
        try
        {
            _decryptGcm = new AesGcm(udpMediaKey, TagSize);
        }
        catch
        {
            _encryptGcm.Dispose();
            throw;
        }
    }

    public static int GetEncryptedPacketLength(int plaintextPayloadLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plaintextPayloadLength);
        return checked(PacketOverhead + plaintextPayloadLength);
    }

    public byte[] EncryptPacket(in MediaFrameHeader header, ReadOnlySpan<byte> plaintextPayload)
    {
        var buffer = new byte[GetEncryptedPacketLength(plaintextPayload.Length)];
        EncryptPacket(in header, plaintextPayload, buffer);
        return buffer;
    }

    public int EncryptPacket(in MediaFrameHeader header, ReadOnlySpan<byte> plaintextPayload, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (header.SessionId != ExpectedSessionId)
        {
            throw new ArgumentException(
                $"MediaFrameHeader.SessionId ({header.SessionId}) が期待される SessionId ({ExpectedSessionId}) と一致しません。",
                nameof(header));
        }

        if (plaintextPayload.Length > MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(plaintextPayload),
                $"ペイロード長が上限 ({MaxPayloadBytes}B) を超えています: {plaintextPayload.Length}B");
        }

        var totalLength = GetEncryptedPacketLength(plaintextPayload.Length);
        if (destination.Length < totalLength)
        {
            throw new ArgumentException(
                $"出力バッファが不足しています。必要={totalLength}B, 指定={destination.Length}B",
                nameof(destination));
        }

        var headerBytes = destination.Slice(0, HeaderSize);
        MediaFrameHeaderCodec.Serialize(in header, headerBytes);

        Span<byte> nonce = stackalloc byte[NonceSize];
        BuildNonce(in header, nonce);

        var ciphertext = destination.Slice(HeaderSize, plaintextPayload.Length);
        var tag = destination.Slice(HeaderSize + plaintextPayload.Length, TagSize);

        lock (_encryptLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _encryptGcm.Encrypt(nonce, plaintextPayload, ciphertext, tag, headerBytes);
        }

        return totalLength;
    }

    public bool TryDecryptPacket(
        ReadOnlySpan<byte> datagram,
        out MediaFrameHeader header,
        Span<byte> plaintextDestination,
        out int plaintextLength)
    {
        header = default;
        plaintextLength = 0;

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (datagram.Length < PacketOverhead)
        {
            return false;
        }

        var payloadLength = datagram.Length - PacketOverhead;
        if (payloadLength > MaxPayloadBytes || plaintextDestination.Length < payloadLength)
        {
            return false;
        }

        var headerBytes = datagram.Slice(0, HeaderSize);
        MediaFrameHeader parsedHeader;
        try
        {
            parsedHeader = MediaFrameHeaderCodec.Deserialize(headerBytes);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        if (parsedHeader.SessionId != ExpectedSessionId)
        {
            return false;
        }

        Span<byte> nonce = stackalloc byte[NonceSize];
        BuildNonce(in parsedHeader, nonce);

        var ciphertext = datagram.Slice(HeaderSize, payloadLength);
        var tag = datagram.Slice(HeaderSize + payloadLength, TagSize);
        var plaintextSlice = plaintextDestination.Slice(0, payloadLength);

        lock (_decryptLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var existingWindow = _replayWindows[parsedHeader.StreamId];
            if (existingWindow is not null && !existingWindow.CanAccept(parsedHeader.SequenceNumber))
            {
                return false;
            }

            try
            {
                _decryptGcm.Decrypt(nonce, ciphertext, tag, plaintextSlice, headerBytes);
            }
            catch (CryptographicException)
            {
                plaintextSlice.Clear();
                return false;
            }

            var window = existingWindow ?? (_replayWindows[parsedHeader.StreamId] = new UdpReplayWindow());
            if (!window.TryRecord(parsedHeader.SequenceNumber))
            {
                plaintextSlice.Clear();
                return false;
            }
        }

        header = parsedHeader;
        plaintextLength = payloadLength;
        return true;
    }

    private static void BuildNonce(in MediaFrameHeader header, Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(0, 4), header.SessionId);
        destination[4] = header.StreamId;
        destination[5] = (byte)header.MediaKind;
        destination[6] = header.Flags;
        destination[7] = 0x00;
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), header.SequenceNumber);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_encryptLock)
        {
            _encryptGcm.Dispose();
        }

        lock (_decryptLock)
        {
            _decryptGcm.Dispose();
            Array.Clear(_replayWindows);
        }
    }
}
