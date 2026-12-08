using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Transport.Tests;

public sealed class SecureUdpMediaTransportTests
{
    [Fact]
    public async Task LoopbackUdp_Delivers50AudioFramesIntact_WhileDroppingTamperedAndWrongSessionDatagrams()
    {
        const uint sessionId = 0xCAFEBABE;
        const int frameCount = 50;
        const int framePayloadBytes = 960;

        var udpKey = RandomNumberGenerator.GetBytes(AesGcmMediaPacketCipher.KeySize);

        await using var receiver = new SecureUdpMediaTransport(
            IPAddress.Loopback,
            bindPort: 0,
            sessionId,
            udpKey);

        Assert.True(receiver.BoundPort > 0);

        var receiverEndPoint = new IPEndPoint(IPAddress.Loopback, receiver.BoundPort);

        await using var sender = new SecureUdpMediaTransport(
            IPAddress.Loopback,
            bindPort: 0,
            sessionId,
            udpKey,
            remoteEndPoint: receiverEndPoint);

        using var attackerSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var wrongSessionCipher = new AesGcmMediaPacketCipher(sessionId ^ 0x0000_FFFF, udpKey);
        using var validSessionCipher = new AesGcmMediaPacketCipher(sessionId, udpKey);

        var expectedFrames = new Dictionary<uint, (MediaFrameHeader Header, byte[] Payload)>(frameCount);
        for (uint seq = 1; seq <= frameCount; seq++)
        {
            var header = new MediaFrameHeader(
                SessionId: sessionId,
                StreamId: 1,
                MediaKind: MediaKind.Audio,
                CodecId: CodecId.PcmS16Le,
                Flags: 0,
                SequenceNumber: seq,
                TimestampMicroseconds: seq * 20_000L);
            var payload = RandomNumberGenerator.GetBytes(framePayloadBytes);
            expectedFrames[seq] = (header, payload);
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var receivedFrames = new List<ReceivedMediaPacket>(frameCount);

        var receiveTask = Task.Run(async () =>
        {
            await foreach (var packet in receiver.ReceiveFramesAsync(cts.Token))
            {
                receivedFrames.Add(packet);
                if (receivedFrames.Count == frameCount)
                {
                    break;
                }
            }
        }, cts.Token);

        for (uint seq = 1; seq <= frameCount; seq++)
        {
            var (header, payload) = expectedFrames[seq];
            await sender.SendFrameAsync(header, payload, cts.Token);

            // ストリーム途中で改ざんデータグラムを注入
            if (seq == 15)
            {
                var tamperedHeader = new MediaFrameHeader(
                    SessionId: sessionId,
                    StreamId: 1,
                    MediaKind: MediaKind.Audio,
                    CodecId: CodecId.PcmS16Le,
                    Flags: 0,
                    SequenceNumber: 9_999,
                    TimestampMicroseconds: 123_456);
                var tamperedDatagram = validSessionCipher.EncryptPacket(in tamperedHeader, payload);
                tamperedDatagram[^1] ^= 0xFF; // AuthTag を改ざん
                await attackerSocket.SendAsync(tamperedDatagram, receiverEndPoint, cts.Token);
            }

            // ストリーム途中で別 SessionId のデータグラムを注入
            if (seq == 30)
            {
                var wrongSessionHeader = new MediaFrameHeader(
                    SessionId: sessionId ^ 0x0000_FFFF,
                    StreamId: 1,
                    MediaKind: MediaKind.Audio,
                    CodecId: CodecId.PcmS16Le,
                    Flags: 0,
                    SequenceNumber: 1,
                    TimestampMicroseconds: 654_321);
                var wrongSessionDatagram = wrongSessionCipher.EncryptPacket(in wrongSessionHeader, payload);
                await attackerSocket.SendAsync(wrongSessionDatagram, receiverEndPoint, cts.Token);
            }

            // ストリーム途中で破損した短小ゴミパケットを注入
            if (seq == 40)
            {
                var garbage = new byte[12];
                BinaryPrimitives.WriteUInt32BigEndian(garbage.AsSpan(0, 4), sessionId);
                await attackerSocket.SendAsync(garbage, receiverEndPoint, cts.Token);
            }
        }

        await receiveTask;

        Assert.Equal(frameCount, receivedFrames.Count);
        Assert.True(
            receiver.DroppedInvalidPacketCount >= 2,
            $"不正データグラムが破棄された件数は 2 以上である必要があります (実際={receiver.DroppedInvalidPacketCount})。");

        var seenSequences = new HashSet<uint>();
        foreach (var received in receivedFrames)
        {
            Assert.True(seenSequences.Add(received.Header.SequenceNumber));
            Assert.True(expectedFrames.TryGetValue(received.Header.SequenceNumber, out var expected));
            Assert.Equal(expected.Header, received.Header);
            Assert.Equal(expected.Payload, received.Payload.ToArray());
        }
    }

    [Fact]
    public async Task SendFrameAsync_ThrowsInvalidOperationException_WhenRemoteEndPointNotConfigured()
    {
        var udpKey = RandomNumberGenerator.GetBytes(AesGcmMediaPacketCipher.KeySize);
        await using var transport = new SecureUdpMediaTransport(
            IPAddress.Loopback,
            bindPort: 0,
            sessionId: 42,
            udpKey,
            remoteEndPoint: null);

        var header = new MediaFrameHeader(
            SessionId: 42,
            StreamId: 0,
            MediaKind: MediaKind.Audio,
            CodecId: CodecId.PcmS16Le,
            Flags: 0,
            SequenceNumber: 1,
            TimestampMicroseconds: 0);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.SendFrameAsync(header, new byte[16]));
    }

    [Fact]
    public async Task DisposeAsync_StopsReceiveFramesAsyncCleanly()
    {
        var udpKey = RandomNumberGenerator.GetBytes(AesGcmMediaPacketCipher.KeySize);
        var transport = new SecureUdpMediaTransport(
            IPAddress.Loopback,
            bindPort: 0,
            sessionId: 77,
            udpKey);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var receiveLoop = Task.Run(async () =>
        {
            await foreach (var _ in transport.ReceiveFramesAsync(cts.Token))
            {
            }
        }, cts.Token);

        await Task.Delay(50, cts.Token);
        await transport.DisposeAsync();
        await receiveLoop;
    }

    [Fact]
    public async Task SecureTcpSession_ExposesRemoteAddress_ForUdpMediaTargeting()
    {
        var options = new TransportOptions
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(200),
            HeartbeatTimeout = TimeSpan.FromSeconds(2),
            HandshakeTimeout = TimeSpan.FromSeconds(5),
        };

        const string psk = "udp-media-targeting-test-psk-2026!";
        await using var server = new SecureTcpServer(IPAddress.Loopback, 0, psk, new PeerId("host"), options);
        var client = new SecureTcpClient(options);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptTask = server.AcceptSessionAsync(cts.Token);
        var connectTask = client.ConnectAsync("127.0.0.1", server.BoundPort, psk, new PeerId("client"), cts.Token);

        await using var serverSession = (SecureTcpSession)await acceptTask;
        await using var clientSession = (SecureTcpSession)await connectTask;

        Assert.Equal(IPAddress.Loopback, serverSession.RemoteAddress);
        Assert.Equal(IPAddress.Loopback, clientSession.RemoteAddress);

        // TCP セッションから取得した RemoteAddress / SessionId / UdpMediaKey で UDP 送受信できることを確認
        var serverKey = new byte[AesGcmMediaPacketCipher.KeySize];
        var clientKey = new byte[AesGcmMediaPacketCipher.KeySize];
        serverSession.CopyUdpMediaKey(serverKey);
        clientSession.CopyUdpMediaKey(clientKey);

        await using var clientUdp = new SecureUdpMediaTransport(
            IPAddress.Loopback,
            0,
            clientSession.SessionId,
            clientKey);

        await using var serverUdp = new SecureUdpMediaTransport(
            IPAddress.Loopback,
            0,
            serverSession.SessionId,
            serverKey,
            new IPEndPoint(serverSession.RemoteAddress!, clientUdp.BoundPort));

        var testHeader = new MediaFrameHeader(
            SessionId: serverSession.SessionId,
            StreamId: 1,
            MediaKind: MediaKind.Audio,
            CodecId: CodecId.PcmS16Le,
            Flags: 0,
            SequenceNumber: 1,
            TimestampMicroseconds: 20_000);
        var testPayload = RandomNumberGenerator.GetBytes(960);

        await serverUdp.SendFrameAsync(testHeader, testPayload, cts.Token);

        await using var enumerator = clientUdp.ReceiveFramesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(testHeader, enumerator.Current.Header);
        Assert.Equal(testPayload, enumerator.Current.Payload.ToArray());
    }

    [Theory]
    [InlineData(SocketError.ConnectionReset, true)]
    [InlineData(SocketError.MessageSize, true)]
    [InlineData(SocketError.NetworkReset, true)]
    [InlineData(SocketError.NetworkUnreachable, true)]
    [InlineData(SocketError.HostUnreachable, true)]
    [InlineData(SocketError.TimedOut, true)]
    [InlineData(SocketError.Interrupted, true)]
    [InlineData(SocketError.OperationAborted, false)]
    [InlineData(SocketError.AddressAlreadyInUse, false)]
    public void IsTransientReceiveSocketError_ClassifiesRecoverableErrors(SocketError error, bool expected)
    {
        Assert.Equal(expected, SecureUdpMediaTransport.IsTransientReceiveSocketError(error));
    }
}
