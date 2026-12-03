using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Transport.Tests;

public sealed class AesGcmFrameCipherTests
{
    private static (AesGcmFrameCipher Client, AesGcmFrameCipher Server) CreatePairedCiphers()
    {
        var keyC2S = RandomNumberGenerator.GetBytes(AesGcmFrameCipher.KeySize);
        var keyS2C = RandomNumberGenerator.GetBytes(AesGcmFrameCipher.KeySize);

        var client = new AesGcmFrameCipher(
            keyC2S,
            keyS2C,
            AesGcmFrameCipher.ClientToServerDirection,
            AesGcmFrameCipher.ServerToClientDirection);

        var server = new AesGcmFrameCipher(
            keyS2C,
            keyC2S,
            AesGcmFrameCipher.ServerToClientDirection,
            AesGcmFrameCipher.ClientToServerDirection);

        return (client, server);
    }

    [Fact]
    public void EncryptDecrypt_RoundtripsBidirectionallyAcrossMultipleFrames()
    {
        var (client, server) = CreatePairedCiphers();
        using (client)
        using (server)
        {
            for (var i = 0; i < 10; i++)
            {
                var c2sPlaintext = Encoding.UTF8.GetBytes($"client-message-{i}");
                var c2sFrame = client.EncryptFrame(c2sPlaintext);

                Assert.Equal(AesGcmFrameCipher.FrameOverhead + c2sPlaintext.Length, c2sFrame.Length);
                Assert.Equal((ulong)(i + 1), BinaryPrimitives.ReadUInt64BigEndian(c2sFrame.AsSpan(4, 8)));

                var decryptedOnServer = server.DecryptFrame(c2sFrame);
                Assert.Equal(c2sPlaintext, decryptedOnServer);

                var s2cPlaintext = Encoding.UTF8.GetBytes($"server-reply-{i}");
                var s2cFrame = server.EncryptFrame(s2cPlaintext);
                var decryptedOnClient = client.DecryptFrame(s2cFrame);
                Assert.Equal(s2cPlaintext, decryptedOnClient);
            }
        }
    }

    [Fact]
    public void EncryptDecrypt_HandlesEmptyPlaintextAndSpanOverloads()
    {
        var (client, server) = CreatePairedCiphers();
        using (client)
        using (server)
        {
            Span<byte> encrypted = stackalloc byte[AesGcmFrameCipher.GetEncryptedFrameLength(0)];
            var written = client.EncryptFrame(ReadOnlySpan<byte>.Empty, encrypted);
            Assert.Equal(AesGcmFrameCipher.FrameOverhead, written);

            var decryptedLen = server.DecryptFrame(encrypted, Span<byte>.Empty);
            Assert.Equal(0, decryptedLen);
        }
    }

    [Fact]
    public void Decrypt_RejectsTamperedCiphertext()
    {
        var (client, server) = CreatePairedCiphers();
        using (client)
        using (server)
        {
            var frame = client.EncryptFrame("sensitive-input-event"u8);
            // Ciphertext 領域の先頭 1 ビットを反転
            frame[AesGcmFrameCipher.LengthPrefixSize + AesGcmFrameCipher.SequenceSize] ^= 0x01;

            Assert.ThrowsAny<CryptographicException>(() => server.DecryptFrame(frame));
        }
    }

    [Fact]
    public void Decrypt_RejectsTamperedTag()
    {
        var (client, server) = CreatePairedCiphers();
        using (client)
        using (server)
        {
            var frame = client.EncryptFrame("sensitive-input-event"u8);
            // 末尾 Tag の 1 ビットを反転
            frame[^1] ^= 0x80;

            Assert.ThrowsAny<CryptographicException>(() => server.DecryptFrame(frame));
        }
    }

    [Fact]
    public void Decrypt_RejectsTamperedSequenceHeaderAndDoesNotPoisonSequenceState()
    {
        var (client, server) = CreatePairedCiphers();
        using (client)
        using (server)
        {
            var frame1 = client.EncryptFrame("frame-1"u8);
            var frame2 = client.EncryptFrame("frame-2"u8);

            // frame1 を正常復号
            Assert.Equal("frame-1"u8.ToArray(), server.DecryptFrame(frame1));

            // 巨大なシーケンス番号を偽装したフレームを投入 → 認証失敗
            var forged = frame2.ToArray();
            BinaryPrimitives.WriteUInt64BigEndian(forged.AsSpan(4, 8), 999_999);
            Assert.ThrowsAny<CryptographicException>(() => server.DecryptFrame(forged));

            // 偽造フレームで _lastReceivedSequence が汚染されておらず、正規 frame2 が受理されること
            Assert.Equal("frame-2"u8.ToArray(), server.DecryptFrame(frame2));
        }
    }

    [Fact]
    public void Decrypt_RejectsReplayAndOutOfOrderFrames()
    {
        var (client, server) = CreatePairedCiphers();
        using (client)
        using (server)
        {
            var frame1 = client.EncryptFrame("one"u8);
            var frame2 = client.EncryptFrame("two"u8);
            var frame3 = client.EncryptFrame("three"u8);

            // frame1 を復号後、同じ frame1 をリプレイ → 拒否
            Assert.Equal("one"u8.ToArray(), server.DecryptFrame(frame1));
            Assert.Throws<CryptographicException>(() => server.DecryptFrame(frame1));

            // frame3 を先に受理した後、古い frame2 が到着 → 順不同として拒否
            Assert.Equal("three"u8.ToArray(), server.DecryptFrame(frame3));
            Assert.Throws<CryptographicException>(() => server.DecryptFrame(frame2));
        }
    }

    [Fact]
    public void Decrypt_RejectsWrongDirectionPrefix()
    {
        var key = RandomNumberGenerator.GetBytes(AesGcmFrameCipher.KeySize);
        using var sender = new AesGcmFrameCipher(
            key,
            key,
            AesGcmFrameCipher.ClientToServerDirection,
            AesGcmFrameCipher.ServerToClientDirection);

        using var wrongDirectionReceiver = new AesGcmFrameCipher(
            key,
            key,
            AesGcmFrameCipher.ClientToServerDirection,
            AesGcmFrameCipher.ServerToClientDirection); // 受信方向が S2C 期待だが送信は C2S

        var frame = sender.EncryptFrame("cross-direction"u8);
        Assert.ThrowsAny<CryptographicException>(() => wrongDirectionReceiver.DecryptFrame(frame));
    }

    [Fact]
    public void Decrypt_RejectsInvalidFrameLengths()
    {
        var (client, server) = CreatePairedCiphers();
        using (client)
        using (server)
        {
            Assert.Throws<CryptographicException>(() => server.DecryptFrame(new byte[3]));

            // 長さヘッダが実長と不一致
            var frame = client.EncryptFrame("abc"u8);
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), 100);
            Assert.Throws<CryptographicException>(() => server.DecryptFrame(frame));
        }
    }
}
