using System.Buffers.Binary;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Transport;

/// <summary>
/// PSK-ECDH 相互認証ハンドシェイクで導出されたセッション鍵とピア情報。
/// 使用完了時に <see cref="Dispose"/> を呼び出して鍵バッファをゼロ消去すること。
/// </summary>
public sealed class HandshakeResult : IDisposable
{
    private bool _disposed;

    public PeerId LocalPeerId { get; }
    public PeerId RemotePeerId { get; }
    public uint SessionId { get; }

    private readonly byte[] _keyTcpC2S;
    private readonly byte[] _keyTcpS2C;
    private readonly byte[] _keyUdpMedia;

    internal HandshakeResult(
        PeerId localPeerId,
        PeerId remotePeerId,
        uint sessionId,
        byte[] keyTcpC2S,
        byte[] keyTcpS2C,
        byte[] keyUdpMedia)
    {
        LocalPeerId = localPeerId;
        RemotePeerId = remotePeerId;
        SessionId = sessionId;
        _keyTcpC2S = keyTcpC2S;
        _keyTcpS2C = keyTcpS2C;
        _keyUdpMedia = keyUdpMedia;
    }

    public ReadOnlySpan<byte> KeyTcpC2S
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _keyTcpC2S;
        }
    }

    public ReadOnlySpan<byte> KeyTcpS2C
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _keyTcpS2C;
        }
    }

    public ReadOnlySpan<byte> KeyUdpMedia
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _keyUdpMedia;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CryptographicOperations.ZeroMemory(_keyTcpC2S);
        CryptographicOperations.ZeroMemory(_keyTcpS2C);
        CryptographicOperations.ZeroMemory(_keyUdpMedia);
    }
}

/// <summary>
/// 一時 ECDH P-256 鍵交換と PSK ベース HKDF + 相互 HMAC-SHA256 認証を行うハンドシェイク実装。
/// 平文フォールバックを持たず、検証失敗時は <see cref="AuthenticationException"/> を送出する。
/// </summary>
public static class PskEcdhHandshake
{
    private const int NonceSize = 32;
    private const int KeySize = 32;
    private const int MacSize = 32;
    private const int SessionIdSize = 4;
    private const int DerivedOutputSize = KeySize * 4 + SessionIdSize; // C2S + S2C + UDP + Auth + SessionId = 132B
    private const int MaxHandshakeMessageSize = 4096;
    private const string NistP256OidValue = "1.2.840.10045.3.1.7";

    private static ReadOnlySpan<byte> HkdfInfo => "ids-v1-keys"u8;
    private static ReadOnlySpan<byte> ClientAuthLabel => "client-auth"u8;
    private static ReadOnlySpan<byte> ServerAuthLabel => "server-auth"u8;

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    public static async Task<HandshakeResult> RunClientAsync(
        Stream stream,
        string preSharedKey,
        PeerId localPeerId,
        CancellationToken cancellationToken = default)
    {
        ValidateInputs(stream, preSharedKey, localPeerId);

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var clientNonce = new byte[NonceSize];
        RandomNumberGenerator.Fill(clientNonce);

        var clientPublicKey = ecdh.PublicKey.ExportSubjectPublicKeyInfo();
        var clientHelloPayload = BuildHelloPayload(
            MessageType.ClientHello,
            ProtocolConstants.ProtocolVersion,
            clientNonce,
            clientPublicKey,
            localPeerId);

        await WriteHandshakeFrameAsync(stream, clientHelloPayload, cancellationToken).ConfigureAwait(false);

        var serverHelloPayload = await ReadHandshakeFrameAsync(stream, cancellationToken).ConfigureAwait(false);
        var serverHello = ParseHelloPayload(serverHelloPayload, MessageType.ServerHello);

        using var derived = DeriveSessionMaterial(
            ecdh,
            serverHello.PublicKey,
            preSharedKey,
            clientNonce,
            serverHello.Nonce,
            clientHelloPayload,
            serverHelloPayload);

        var clientAuthPayload = BuildAuthPayload(MessageType.ClientAuth, derived.ExpectedClientMac);
        await WriteHandshakeFrameAsync(stream, clientAuthPayload, cancellationToken).ConfigureAwait(false);

        var serverAuthPayload = await ReadHandshakeFrameAsync(stream, cancellationToken).ConfigureAwait(false);
        var receivedServerMac = ParseAuthPayload(serverAuthPayload, MessageType.ServerAuth);

        if (!CryptographicOperations.FixedTimeEquals(receivedServerMac, derived.ExpectedServerMac))
        {
            throw new AuthenticationException("サーバーの相互認証 MAC 検証に失敗しました。");
        }

        return derived.DetachHandshakeResult(localPeerId, serverHello.PeerId);
    }

    public static async Task<HandshakeResult> RunServerAsync(
        Stream stream,
        string preSharedKey,
        PeerId localPeerId,
        CancellationToken cancellationToken = default)
    {
        ValidateInputs(stream, preSharedKey, localPeerId);

        var clientHelloPayload = await ReadHandshakeFrameAsync(stream, cancellationToken).ConfigureAwait(false);
        var clientHello = ParseHelloPayload(clientHelloPayload, MessageType.ClientHello);

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var serverNonce = new byte[NonceSize];
        RandomNumberGenerator.Fill(serverNonce);

        var serverPublicKey = ecdh.PublicKey.ExportSubjectPublicKeyInfo();
        var serverHelloPayload = BuildHelloPayload(
            MessageType.ServerHello,
            ProtocolConstants.ProtocolVersion,
            serverNonce,
            serverPublicKey,
            localPeerId);

        using var derived = DeriveSessionMaterial(
            ecdh,
            clientHello.PublicKey,
            preSharedKey,
            clientHello.Nonce,
            serverNonce,
            clientHelloPayload,
            serverHelloPayload);

        await WriteHandshakeFrameAsync(stream, serverHelloPayload, cancellationToken).ConfigureAwait(false);

        var clientAuthPayload = await ReadHandshakeFrameAsync(stream, cancellationToken).ConfigureAwait(false);
        var receivedClientMac = ParseAuthPayload(clientAuthPayload, MessageType.ClientAuth);

        if (!CryptographicOperations.FixedTimeEquals(receivedClientMac, derived.ExpectedClientMac))
        {
            throw new AuthenticationException("クライアントの相互認証 MAC 検証に失敗しました。");
        }

        var serverAuthPayload = BuildAuthPayload(MessageType.ServerAuth, derived.ExpectedServerMac);
        await WriteHandshakeFrameAsync(stream, serverAuthPayload, cancellationToken).ConfigureAwait(false);

        return derived.DetachHandshakeResult(localPeerId, clientHello.PeerId);
    }

    private static void ValidateInputs(Stream stream, string preSharedKey, PeerId localPeerId)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(preSharedKey);

        if (!localPeerId.IsValid)
        {
            throw new ArgumentException("LocalPeerId が空または空白です。", nameof(localPeerId));
        }

        var peerIdBytes = StrictUtf8.GetByteCount(localPeerId.Value);
        if (peerIdBytes is < 1 or > ProtocolMessageCodec.MaxPeerIdBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(localPeerId),
                $"LocalPeerId の UTF-8 バイト長は 1〜{ProtocolMessageCodec.MaxPeerIdBytes} の範囲である必要があります。");
        }
    }

    private static byte[] BuildHelloPayload(
        MessageType messageType,
        ushort protocolVersion,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> publicKeySpki,
        PeerId peerId)
    {
        var peerIdBytes = StrictUtf8.GetBytes(peerId.Value);
        var totalLength = 1 + sizeof(ushort) + NonceSize + sizeof(ushort) + publicKeySpki.Length + sizeof(ushort) + peerIdBytes.Length;
        var payload = new byte[totalLength];
        var span = payload.AsSpan();
        var offset = 0;

        span[offset++] = (byte)messageType;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, sizeof(ushort)), protocolVersion);
        offset += sizeof(ushort);

        nonce.CopyTo(span.Slice(offset, NonceSize));
        offset += NonceSize;

        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, sizeof(ushort)), (ushort)publicKeySpki.Length);
        offset += sizeof(ushort);
        publicKeySpki.CopyTo(span.Slice(offset, publicKeySpki.Length));
        offset += publicKeySpki.Length;

        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, sizeof(ushort)), (ushort)peerIdBytes.Length);
        offset += sizeof(ushort);
        peerIdBytes.CopyTo(span.Slice(offset, peerIdBytes.Length));

        return payload;
    }

    private static HelloMessageData ParseHelloPayload(ReadOnlySpan<byte> payload, MessageType expectedType)
    {
        const int minLength = 1 + sizeof(ushort) + NonceSize + sizeof(ushort) + sizeof(ushort);
        if (payload.Length < minLength)
        {
            throw new AuthenticationException($"{expectedType} メッセージが途中で切れています。");
        }

        var offset = 0;
        var messageType = (MessageType)payload[offset++];
        if (messageType != expectedType)
        {
            throw new AuthenticationException($"ハンドシェイクメッセージ種別が不正です。期待={expectedType}, 実際={messageType}");
        }

        var version = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset, sizeof(ushort)));
        offset += sizeof(ushort);
        if (version != ProtocolConstants.ProtocolVersion)
        {
            throw new AuthenticationException(
                $"プロトコルバージョンが一致しません。期待={ProtocolConstants.ProtocolVersion}, 受信={version}");
        }

        var nonce = payload.Slice(offset, NonceSize).ToArray();
        offset += NonceSize;

        var publicKeyLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset, sizeof(ushort)));
        offset += sizeof(ushort);
        if (publicKeyLength == 0 || offset + publicKeyLength + sizeof(ushort) > payload.Length)
        {
            throw new AuthenticationException($"{expectedType} の公開鍵長が不正です。");
        }

        var publicKey = payload.Slice(offset, publicKeyLength).ToArray();
        offset += publicKeyLength;

        var peerIdLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset, sizeof(ushort)));
        offset += sizeof(ushort);
        if (peerIdLength is < 1 or > ProtocolMessageCodec.MaxPeerIdBytes || offset + peerIdLength != payload.Length)
        {
            throw new AuthenticationException($"{expectedType} の PeerId 長が不正です。");
        }

        string peerIdText;
        try
        {
            peerIdText = StrictUtf8.GetString(payload.Slice(offset, peerIdLength));
        }
        catch (DecoderFallbackException ex)
        {
            throw new AuthenticationException($"{expectedType} の PeerId が不正な UTF-8 です。", ex);
        }

        var peerId = new PeerId(peerIdText);
        if (!peerId.IsValid)
        {
            throw new AuthenticationException($"{expectedType} の PeerId が空白のみです。");
        }

        return new HelloMessageData(nonce, publicKey, peerId);
    }

    private static byte[] BuildAuthPayload(MessageType messageType, ReadOnlySpan<byte> mac)
    {
        var payload = new byte[1 + MacSize];
        payload[0] = (byte)messageType;
        mac.CopyTo(payload.AsSpan(1, MacSize));
        return payload;
    }

    private static ReadOnlySpan<byte> ParseAuthPayload(ReadOnlySpan<byte> payload, MessageType expectedType)
    {
        if (payload.Length != 1 + MacSize)
        {
            throw new AuthenticationException($"{expectedType} メッセージ長が不正です: {payload.Length}B");
        }

        if ((MessageType)payload[0] != expectedType)
        {
            throw new AuthenticationException($"認証メッセージ種別が不正です。期待={expectedType}, 実際={(MessageType)payload[0]}");
        }

        return payload.Slice(1, MacSize);
    }

    private static DerivedMaterial DeriveSessionMaterial(
        ECDiffieHellman localEcdh,
        byte[] remotePublicKeySpki,
        string preSharedKey,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientHelloPayload,
        ReadOnlySpan<byte> serverHelloPayload)
    {
        byte[]? sharedSecret = null;
        byte[]? pskBytes = null;
        byte[]? ikm = null;
        var salt = new byte[NonceSize * 2];
        var okm = new byte[DerivedOutputSize];
        var authKey = new byte[KeySize];

        try
        {
            using var remoteEcdh = ECDiffieHellman.Create();
            try
            {
                remoteEcdh.ImportSubjectPublicKeyInfo(remotePublicKeySpki, out var bytesRead);
                if (bytesRead != remotePublicKeySpki.Length)
                {
                    throw new AuthenticationException("ピア公開鍵に余剰データが含まれています。");
                }

                var parameters = remoteEcdh.ExportParameters(includePrivateParameters: false);
                var oid = parameters.Curve.Oid;
                var isNistP256 = remoteEcdh.KeySize == 256 &&
                    (string.Equals(oid?.Value, NistP256OidValue, StringComparison.Ordinal) ||
                     string.Equals(oid?.FriendlyName, "nistP256", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(oid?.FriendlyName, "ECDSA_P256", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(oid?.FriendlyName, "ECDH_P256", StringComparison.OrdinalIgnoreCase));

                if (!isNistP256)
                {
                    throw new AuthenticationException("ピア公開鍵が P-256 曲線ではありません。");
                }

                sharedSecret = localEcdh.DeriveRawSecretAgreement(remoteEcdh.PublicKey);
            }
            catch (CryptographicException ex)
            {
                throw new AuthenticationException("ピア公開鍵の検証または ECDH 鍵合意に失敗しました。", ex);
            }

            pskBytes = StrictUtf8.GetBytes(preSharedKey);
            ikm = new byte[sharedSecret.Length + pskBytes.Length];
            sharedSecret.CopyTo(ikm, 0);
            pskBytes.CopyTo(ikm, sharedSecret.Length);

            clientNonce.CopyTo(salt.AsSpan(0, NonceSize));
            serverNonce.CopyTo(salt.AsSpan(NonceSize, NonceSize));

            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, okm, salt, HkdfInfo);

            var keyTcpC2S = okm.AsSpan(0, KeySize).ToArray();
            var keyTcpS2C = okm.AsSpan(KeySize, KeySize).ToArray();
            var keyUdpMedia = okm.AsSpan(KeySize * 2, KeySize).ToArray();
            okm.AsSpan(KeySize * 3, KeySize).CopyTo(authKey);
            var sessionId = BinaryPrimitives.ReadUInt32BigEndian(okm.AsSpan(KeySize * 4, SessionIdSize));

            Span<byte> transcriptHash = stackalloc byte[32];
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                sha.AppendData(clientHelloPayload);
                sha.AppendData(serverHelloPayload);
                sha.GetHashAndReset(transcriptHash);
            }

            var expectedClientMac = ComputeTranscriptMac(authKey, ClientAuthLabel, transcriptHash);
            var expectedServerMac = ComputeTranscriptMac(authKey, ServerAuthLabel, transcriptHash);

            return new DerivedMaterial(
                sessionId,
                keyTcpC2S,
                keyTcpS2C,
                keyUdpMedia,
                expectedClientMac,
                expectedServerMac);
        }
        finally
        {
            if (sharedSecret is not null)
            {
                CryptographicOperations.ZeroMemory(sharedSecret);
            }

            if (pskBytes is not null)
            {
                CryptographicOperations.ZeroMemory(pskBytes);
            }

            if (ikm is not null)
            {
                CryptographicOperations.ZeroMemory(ikm);
            }

            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(okm);
            CryptographicOperations.ZeroMemory(authKey);
        }
    }

    private static byte[] ComputeTranscriptMac(
        ReadOnlySpan<byte> authKey,
        ReadOnlySpan<byte> label,
        ReadOnlySpan<byte> transcriptHash)
    {
        Span<byte> input = stackalloc byte[label.Length + transcriptHash.Length];
        label.CopyTo(input);
        transcriptHash.CopyTo(input.Slice(label.Length));

        var mac = new byte[MacSize];
        HMACSHA256.HashData(authKey, input, mac);
        return mac;
    }

    private static async Task WriteHandshakeFrameAsync(
        Stream stream,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        var frame = new byte[sizeof(int) + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, sizeof(int)), payload.Length);
        payload.CopyTo(frame, sizeof(int));

        try
        {
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new AuthenticationException("ハンドシェイク送信中に接続が切断されました。", ex);
        }
    }

    private static async Task<byte[]> ReadHandshakeFrameAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var lengthPrefix = new byte[sizeof(int)];
        try
        {
            await stream.ReadExactlyAsync(lengthPrefix, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException ex)
        {
            throw new AuthenticationException("ハンドシェイク中にピアが接続を閉じました。", ex);
        }
        catch (IOException ex)
        {
            throw new AuthenticationException("ハンドシェイク受信中に接続が切断されました。", ex);
        }

        var length = BinaryPrimitives.ReadInt32BigEndian(lengthPrefix);
        if (length is <= 0 or > MaxHandshakeMessageSize)
        {
            throw new AuthenticationException($"ハンドシェイクフレーム長が不正です: {length}B");
        }

        var payload = new byte[length];
        try
        {
            await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException ex)
        {
            throw new AuthenticationException("ハンドシェイク本文の受信途中でピアが接続を閉じました。", ex);
        }
        catch (IOException ex)
        {
            throw new AuthenticationException("ハンドシェイク本文の受信中に接続が切断されました。", ex);
        }

        return payload;
    }

    private readonly record struct HelloMessageData(byte[] Nonce, byte[] PublicKey, PeerId PeerId);

    private sealed class DerivedMaterial : IDisposable
    {
        private bool _detached;
        private bool _disposed;

        public uint SessionId { get; }
        public byte[] KeyTcpC2S { get; }
        public byte[] KeyTcpS2C { get; }
        public byte[] KeyUdpMedia { get; }
        public byte[] ExpectedClientMac { get; }
        public byte[] ExpectedServerMac { get; }

        public DerivedMaterial(
            uint sessionId,
            byte[] keyTcpC2S,
            byte[] keyTcpS2C,
            byte[] keyUdpMedia,
            byte[] expectedClientMac,
            byte[] expectedServerMac)
        {
            SessionId = sessionId;
            KeyTcpC2S = keyTcpC2S;
            KeyTcpS2C = keyTcpS2C;
            KeyUdpMedia = keyUdpMedia;
            ExpectedClientMac = expectedClientMac;
            ExpectedServerMac = expectedServerMac;
        }

        public HandshakeResult DetachHandshakeResult(PeerId localPeerId, PeerId remotePeerId)
        {
            _detached = true;
            return new HandshakeResult(
                localPeerId,
                remotePeerId,
                SessionId,
                KeyTcpC2S,
                KeyTcpS2C,
                KeyUdpMedia);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CryptographicOperations.ZeroMemory(ExpectedClientMac);
            CryptographicOperations.ZeroMemory(ExpectedServerMac);

            if (!_detached)
            {
                CryptographicOperations.ZeroMemory(KeyTcpC2S);
                CryptographicOperations.ZeroMemory(KeyTcpS2C);
                CryptographicOperations.ZeroMemory(KeyUdpMedia);
            }
        }
    }
}
