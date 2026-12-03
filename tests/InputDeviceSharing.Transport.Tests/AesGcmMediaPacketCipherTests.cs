using System.Buffers.Binary;
using System.Security.Cryptography;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Transport.Tests;

public sealed class AesGcmMediaPacketCipherTests
{
    private const uint SessionId = 0x1A2B3C4D;

    private static (AesGcmMediaPacketCipher Sender, AesGcmMediaPacketCipher Receiver, byte[] Key) CreatePair(
        uint sessionId = SessionId,
        int maxPayloadBytes = AesGcmMediaPacketCipher.DefaultMaxPayloadBytes)
    {
        var key = RandomNumberGenerator.GetBytes(AesGcmMediaPacketCipher.KeySize);
        var sender = new AesGcmMediaPacketCipher(sessionId, key, maxPayloadBytes);
        var receiver = new AesGcmMediaPacketCipher(sessionId, key, maxPayloadBytes);
        return (sender, receiver, key);
    }

    private static MediaFrameHeader CreateAudioHeader(
        uint sequenceNumber,
        uint sessionId = SessionId,
        byte streamId = 1,
        byte flags = 0,
        long timestampUs = 123_456_789) =>
        new(
            SessionId: sessionId,
            StreamId: streamId,
            MediaKind: MediaKind.Audio,
            CodecId: CodecId.PcmS16Le,
            Flags: flags,
            SequenceNumber: sequenceNumber,
            TimestampMicroseconds: timestampUs);

    [Fact]
    public void EncryptDecrypt_RoundtripsAudioAndEmptyPayloads()
    {
        var (sender, receiver, _) = CreatePair();
        using (sender)
        using (receiver)
        {
            var payload = RandomNumberGenerator.GetBytes(960);
            var header = CreateAudioHeader(sequenceNumber: 1, flags: 0x03, timestampUs: 987_654_321);

            var encrypted = new byte[AesGcmMediaPacketCipher.GetEncryptedPacketLength(payload.Length)];
            var written = sender.EncryptPacket(in header, payload, encrypted);
            Assert.Equal(20 + 960 + 16, written);

            var decrypted = new byte[payload.Length];
            var ok = receiver.TryDecryptPacket(encrypted, out var parsedHeader, decrypted, out var plaintextLen);
            Assert.True(ok);
            Assert.Equal(header, parsedHeader);
            Assert.Equal(payload.Length, plaintextLen);
            Assert.Equal(payload, decrypted);

            // 空ペイロード（0B）も正常往復すること
            var emptyHeader = CreateAudioHeader(sequenceNumber: 2);
            var emptyPacket = sender.EncryptPacket(in emptyHeader, ReadOnlySpan<byte>.Empty);
            Assert.Equal(AesGcmMediaPacketCipher.PacketOverhead, emptyPacket.Length);

            var emptyOk = receiver.TryDecryptPacket(emptyPacket, out var emptyParsed, Span<byte>.Empty, out var emptyLen);
            Assert.True(emptyOk);
            Assert.Equal(emptyHeader, emptyParsed);
            Assert.Equal(0, emptyLen);
        }
    }

    [Fact]
    public void TryDecrypt_RejectsTamperedHeaderAad()
    {
        var (sender, receiver, _) = CreatePair();
        using (sender)
        using (receiver)
        {
            var payload = RandomNumberGenerator.GetBytes(128);
            var header = CreateAudioHeader(sequenceNumber: 5);
            var packet = sender.EncryptPacket(in header, payload);
            var output = new byte[payload.Length];

            // Timestamp (bytes 12..19) は Nonce には入らないが AAD に含まれるため改ざん検知されること
            var tamperedTimestamp = packet.ToArray();
            tamperedTimestamp[19] ^= 0x01;
            Assert.False(receiver.TryDecryptPacket(tamperedTimestamp, out _, output, out _));

            // CodecId (byte 6) 改ざん（有効な CodecId.Opus へ差し替え）も AAD により検知されること
            var tamperedCodec = packet.ToArray();
            tamperedCodec[6] = (byte)CodecId.Opus;
            Assert.False(receiver.TryDecryptPacket(tamperedCodec, out _, output, out _));

            // Flags (byte 7) 改ざんも検知されること
            var tamperedFlags = packet.ToArray();
            tamperedFlags[7] ^= 0x01;
            Assert.False(receiver.TryDecryptPacket(tamperedFlags, out _, output, out _));

            // 正規パケットは引き続き復号できること
            Assert.True(receiver.TryDecryptPacket(packet, out var parsed, output, out var len));
            Assert.Equal(header, parsed);
            Assert.Equal(payload.Length, len);
            Assert.Equal(payload, output);
        }
    }

    [Fact]
    public void TryDecrypt_RejectsTamperedCiphertextAndTag()
    {
        var (sender, receiver, _) = CreatePair();
        using (sender)
        using (receiver)
        {
            var payload = RandomNumberGenerator.GetBytes(256);
            var header = CreateAudioHeader(sequenceNumber: 10);
            var packet = sender.EncryptPacket(in header, payload);
            var output = new byte[payload.Length];

            var tamperedCiphertext = packet.ToArray();
            tamperedCiphertext[AesGcmMediaPacketCipher.HeaderSize + 10] ^= 0x40;
            Assert.False(receiver.TryDecryptPacket(tamperedCiphertext, out _, output, out _));

            var tamperedTag = packet.ToArray();
            tamperedTag[^1] ^= 0x80;
            Assert.False(receiver.TryDecryptPacket(tamperedTag, out _, output, out _));
        }
    }

    [Fact]
    public void EncryptAndDecrypt_RejectWrongSessionId()
    {
        var (sender, receiver, key) = CreatePair(SessionId);
        using var otherSessionSender = new AesGcmMediaPacketCipher(SessionId + 1, key);
        using (sender)
        using (receiver)
        {
            var payload = RandomNumberGenerator.GetBytes(64);
            var wrongHeader = CreateAudioHeader(sequenceNumber: 1, sessionId: SessionId + 1);

            Assert.Throws<ArgumentException>(() => sender.EncryptPacket(in wrongHeader, payload));

            var wrongSessionPacket = otherSessionSender.EncryptPacket(in wrongHeader, payload);
            var output = new byte[payload.Length];
            Assert.False(receiver.TryDecryptPacket(wrongSessionPacket, out _, output, out _));
        }
    }

    [Fact]
    public void TryDecrypt_RejectsReplay_AndAcceptsOutOfOrderWithinWindow()
    {
        var (sender, receiver, _) = CreatePair();
        using (sender)
        using (receiver)
        {
            var packets = new Dictionary<uint, (MediaFrameHeader Header, byte[] Payload, byte[] Wire)>();
            for (uint seq = 1; seq <= 80; seq++)
            {
                var hdr = CreateAudioHeader(seq);
                var data = RandomNumberGenerator.GetBytes(32);
                var wire = sender.EncryptPacket(in hdr, data);
                packets[seq] = (hdr, data, wire);
            }

            var output = new byte[32];

            // seq 80 を先に受信 → ウィンドウは [17, 80]
            Assert.True(receiver.TryDecryptPacket(packets[80].Wire, out var h80, output, out _));
            Assert.Equal(packets[80].Header, h80);
            Assert.Equal(packets[80].Payload, output);

            // seq 80 のリプレイは拒否
            Assert.False(receiver.TryDecryptPacket(packets[80].Wire, out _, output, out _));

            // ウィンドウ内の順不同パケット (seq 17, 50, 79) は受理され、2回目は拒否
            foreach (var seq in new uint[] { 17, 50, 79 })
            {
                Assert.True(receiver.TryDecryptPacket(packets[seq].Wire, out var hdr, output, out var len));
                Assert.Equal(packets[seq].Header, hdr);
                Assert.Equal(32, len);
                Assert.Equal(packets[seq].Payload, output);

                Assert.False(receiver.TryDecryptPacket(packets[seq].Wire, out _, output, out _));
            }

            // ウィンドウ下限より古い seq 16, 1 は拒否
            Assert.False(receiver.TryDecryptPacket(packets[16].Wire, out _, output, out _));
            Assert.False(receiver.TryDecryptPacket(packets[1].Wire, out _, output, out _));
        }
    }

    [Fact]
    public void TryDecrypt_ForgedPacketWithHugeSequence_DoesNotPoisonReplayWindow()
    {
        var (sender, receiver, _) = CreatePair();
        using (sender)
        using (receiver)
        {
            var payload1 = RandomNumberGenerator.GetBytes(64);
            var payload2 = RandomNumberGenerator.GetBytes(64);
            var hdr1 = CreateAudioHeader(sequenceNumber: 1);
            var hdr2 = CreateAudioHeader(sequenceNumber: 2);

            var pkt1 = sender.EncryptPacket(in hdr1, payload1);
            var pkt2 = sender.EncryptPacket(in hdr2, payload2);
            var output = new byte[64];

            Assert.True(receiver.TryDecryptPacket(pkt1, out _, output, out _));
            Assert.Equal(payload1, output);

            // 巨大シーケンス番号を偽装したパケットを注入（認証タグ不一致で拒否されるはず）
            var forged = pkt2.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(forged.AsSpan(8, 4), 1_000_000);
            Assert.False(receiver.TryDecryptPacket(forged, out _, output, out _));

            // ウィンドウが 1_000_000 に汚染されておらず、正規の pkt2 が問題なく受理されること
            Assert.True(receiver.TryDecryptPacket(pkt2, out var parsed2, output, out var len2));
            Assert.Equal(hdr2, parsed2);
            Assert.Equal(64, len2);
            Assert.Equal(payload2, output);
        }
    }

    [Fact]
    public void TryDecrypt_IsolatesReplayWindowsPerStreamId()
    {
        var (sender, receiver, _) = CreatePair();
        using (sender)
        using (receiver)
        {
            var audioHeader = CreateAudioHeader(sequenceNumber: 1, streamId: 1);
            var videoHeader = new MediaFrameHeader(
                SessionId: SessionId,
                StreamId: 2,
                MediaKind: MediaKind.Video,
                CodecId: CodecId.H264,
                Flags: 0,
                SequenceNumber: 1,
                TimestampMicroseconds: 555);

            var audioPayload = RandomNumberGenerator.GetBytes(48);
            var videoPayload = RandomNumberGenerator.GetBytes(48);

            var audioPkt = sender.EncryptPacket(in audioHeader, audioPayload);
            var videoPkt = sender.EncryptPacket(in videoHeader, videoPayload);

            var output = new byte[48];
            Assert.True(receiver.TryDecryptPacket(audioPkt, out _, output, out _));
            // 同一 SequenceNumber=1 でも StreamId が異なれば受理されること
            Assert.True(receiver.TryDecryptPacket(videoPkt, out var parsedVideo, output, out _));
            Assert.Equal(videoHeader, parsedVideo);
            Assert.Equal(videoPayload, output);
        }
    }

    [Fact]
    public void TryDecrypt_ReturnsFalseCleanly_ForMalformedOrWrongKeyDatagrams()
    {
        var (sender, receiver, _) = CreatePair();
        var wrongKey = RandomNumberGenerator.GetBytes(AesGcmMediaPacketCipher.KeySize);
        using var wrongKeyReceiver = new AesGcmMediaPacketCipher(SessionId, wrongKey);
        using (sender)
        using (receiver)
        {
            var output = new byte[128];

            // 短すぎるパケット
            Assert.False(receiver.TryDecryptPacket(new byte[10], out _, output, out _));
            Assert.False(receiver.TryDecryptPacket(new byte[AesGcmMediaPacketCipher.PacketOverhead - 1], out _, output, out _));

            // 不正な MediaKind / CodecId を含むランダムゴミデータグラムでも例外を投げないこと
            var garbage = new byte[64];
            BinaryPrimitives.WriteUInt32BigEndian(garbage.AsSpan(0, 4), SessionId);
            garbage[5] = 0xFF; // 未定義 MediaKind
            garbage[6] = 0xFF; // 未定義 CodecId
            Assert.False(receiver.TryDecryptPacket(garbage, out _, output, out _));

            // 鍵不一致
            var hdr = CreateAudioHeader(sequenceNumber: 1);
            var pkt = sender.EncryptPacket(in hdr, RandomNumberGenerator.GetBytes(32));
            Assert.False(wrongKeyReceiver.TryDecryptPacket(pkt, out _, output, out _));

            // 不正鍵長コンストラクタ
            Assert.Throws<ArgumentException>(() => new AesGcmMediaPacketCipher(SessionId, new byte[16]));
        }
    }
}
