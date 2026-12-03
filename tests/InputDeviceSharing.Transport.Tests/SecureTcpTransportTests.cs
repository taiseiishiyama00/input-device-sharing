using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Transport.Tests;

public sealed class SecureTcpTransportTests
{
    private const string SharedPsk = "ids-test-preshared-secret-2026!";

    [Fact]
    public async Task HandshakeAndBidirectionalExchange_SucceedsWhenPskMatches()
    {
        var options = new TransportOptions
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(150),
            HeartbeatTimeout = TimeSpan.FromSeconds(2),
            HandshakeTimeout = TimeSpan.FromSeconds(5),
        };

        var serverPeerId = new PeerId("host-pc");
        var clientPeerId = new PeerId("client-pc");

        await using var server = new SecureTcpServer(IPAddress.Loopback, 0, SharedPsk, serverPeerId, options);
        Assert.True(server.BoundPort > 0);

        var client = new SecureTcpClient(options);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptTask = server.AcceptSessionAsync(cts.Token);
        var connectTask = client.ConnectAsync("127.0.0.1", server.BoundPort, SharedPsk, clientPeerId, cts.Token);

        await using var serverSession = (SecureTcpSession)await acceptTask;
        await using var clientSession = (SecureTcpSession)await connectTask;

        Assert.True(serverSession.IsConnected);
        Assert.True(clientSession.IsConnected);
        Assert.Equal(serverPeerId, serverSession.LocalPeerId);
        Assert.Equal(clientPeerId, serverSession.RemotePeerId);
        Assert.Equal(clientPeerId, clientSession.LocalPeerId);
        Assert.Equal(serverPeerId, clientSession.RemotePeerId);
        Assert.Equal(serverSession.SessionId, clientSession.SessionId);

        // 導出された UDP メディア鍵も双方で一致していること
        var serverUdpKey = new byte[32];
        var clientUdpKey = new byte[32];
        serverSession.CopyUdpMediaKey(serverUdpKey);
        clientSession.CopyUdpMediaKey(clientUdpKey);
        Assert.Equal(serverUdpKey, clientUdpKey);

        // 双方向メッセージ送受信（ハートビートが内部処理され ReceiveAsync に混入しないことも確認）
        ProtocolMessage[] clientToServerMessages =
        [
            new FocusEnterMessage(clientPeerId, ScreenEdge.Right, 0.42),
            new MouseMoveRelativeMessage(15, -8),
            new KeyEventMessage(0x41, 0x1E, KeyFlags.None),
            new ReleaseAllKeysMessage(),
        ];

        ProtocolMessage[] serverToClientMessages =
        [
            new FocusReturnMessage(clientPeerId, ScreenEdge.Left, 0.5),
            new AudioGateMessage(clientPeerId, true),
        ];

        foreach (var msg in clientToServerMessages)
        {
            await clientSession.SendAsync(msg, cts.Token);
        }

        // ハートビート間隔を跨いでも切断されず内部フィルタされることを確認
        await Task.Delay(TimeSpan.FromMilliseconds(250), cts.Token);
        Assert.True(clientSession.IsConnected);
        Assert.True(serverSession.IsConnected);

        foreach (var msg in serverToClientMessages)
        {
            await serverSession.SendAsync(msg, cts.Token);
        }

        var receivedOnServer = await ReadExactAsync(serverSession, clientToServerMessages.Length, cts.Token);
        var receivedOnClient = await ReadExactAsync(clientSession, serverToClientMessages.Length, cts.Token);

        Assert.Equal(clientToServerMessages, receivedOnServer);
        Assert.Equal(serverToClientMessages, receivedOnClient);
    }

    [Fact]
    public async Task Handshake_RejectsBothSidesWithAuthenticationException_WhenPskMismatches()
    {
        var options = new TransportOptions
        {
            HandshakeTimeout = TimeSpan.FromSeconds(5),
        };

        await using var server = new SecureTcpServer(
            IPAddress.Loopback,
            0,
            "server-correct-psk",
            new PeerId("host-pc"),
            options);

        var client = new SecureTcpClient(options);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptTask = server.AcceptSessionAsync(cts.Token);
        var connectTask = client.ConnectAsync(
            "127.0.0.1",
            server.BoundPort,
            "client-wrong-psk",
            new PeerId("client-pc"),
            cts.Token);

        await Assert.ThrowsAsync<AuthenticationException>(() => acceptTask);
        await Assert.ThrowsAsync<AuthenticationException>(() => connectTask);
    }

    [Fact]
    public async Task Handshake_RejectsProtocolVersionMismatchWithAuthenticationException()
    {
        var options = new TransportOptions
        {
            HandshakeTimeout = TimeSpan.FromSeconds(5),
        };

        await using var server = new SecureTcpServer(
            IPAddress.Loopback,
            0,
            SharedPsk,
            new PeerId("host-pc"),
            options);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptTask = server.AcceptSessionAsync(cts.Token);

        using var rawClient = new TcpClient { NoDelay = true };
        await rawClient.ConnectAsync(IPAddress.Loopback, server.BoundPort, cts.Token);
        await using var stream = rawClient.GetStream();

        // 不正なプロトコルバージョン (99) を含む ClientHello を送信
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var spki = ecdh.PublicKey.ExportSubjectPublicKeyInfo();
        var peerId = "client"u8.ToArray();
        var payload = new byte[1 + 2 + 32 + 2 + spki.Length + 2 + peerId.Length];
        var offset = 0;
        payload[offset++] = (byte)MessageType.ClientHello;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(offset, 2), 99);
        offset += 2;
        RandomNumberGenerator.Fill(payload.AsSpan(offset, 32));
        offset += 32;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(offset, 2), (ushort)spki.Length);
        offset += 2;
        spki.CopyTo(payload, offset);
        offset += spki.Length;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(offset, 2), (ushort)peerId.Length);
        offset += 2;
        peerId.CopyTo(payload, offset);

        var frame = new byte[4 + payload.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), payload.Length);
        payload.CopyTo(frame, 4);

        await stream.WriteAsync(frame, cts.Token);
        await stream.FlushAsync(cts.Token);

        await Assert.ThrowsAsync<AuthenticationException>(() => acceptTask);
    }

    [Fact]
    public async Task TamperedEncryptedWireFrame_TerminatesSessionWithCryptoFailureAndDisconnects()
    {
        var options = new TransportOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(5),
            HeartbeatTimeout = TimeSpan.FromSeconds(15),
            HandshakeTimeout = TimeSpan.FromSeconds(5),
        };

        using var rawListener = new TcpListener(IPAddress.Loopback, 0);
        rawListener.Start();
        var port = ((IPEndPoint)rawListener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = new SecureTcpClient(options);

        var rawAcceptTask = rawListener.AcceptTcpClientAsync(cts.Token);
        var clientConnectTask = client.ConnectAsync("127.0.0.1", port, SharedPsk, new PeerId("client-pc"), cts.Token);

        using var rawServerClient = await rawAcceptTask;
        rawServerClient.NoDelay = true;
        await using var rawStream = rawServerClient.GetStream();

        using var serverHandshake = await PskEcdhHandshake.RunServerAsync(
            rawStream,
            SharedPsk,
            new PeerId("raw-server"),
            cts.Token);

        await using var clientSession = await clientConnectTask;

        var disconnectedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        clientSession.Disconnected += reason => disconnectedTcs.TrySetResult(reason);

        using var rawCipher = new AesGcmFrameCipher(
            sendKey: serverHandshake.KeyTcpS2C,
            receiveKey: serverHandshake.KeyTcpC2S,
            sendDirectionPrefix: AesGcmFrameCipher.ServerToClientDirection,
            receiveDirectionPrefix: AesGcmFrameCipher.ClientToServerDirection);

        // 正規フレームを生成した後、暗号文 1 バイトを改ざんして送信
        var payload = ProtocolMessageCodec.Serialize(new MouseMoveRelativeMessage(42, -7));
        var tamperedFrame = rawCipher.EncryptFrame(payload);
        tamperedFrame[AesGcmFrameCipher.LengthPrefixSize + AesGcmFrameCipher.SequenceSize] ^= 0xFF;

        await rawStream.WriteAsync(tamperedFrame, cts.Token);
        await rawStream.FlushAsync(cts.Token);

        await Assert.ThrowsAnyAsync<CryptographicException>(async () =>
        {
            await foreach (var _ in clientSession.ReceiveAsync(cts.Token))
            {
            }
        });

        var disconnectReason = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3), cts.Token);
        Assert.False(string.IsNullOrWhiteSpace(disconnectReason));
        Assert.False(clientSession.IsConnected);
    }

    [Fact]
    public async Task HeartbeatTimeout_TriggersDisconnectedAutomatically()
    {
        var options = new TransportOptions
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(100),
            HeartbeatTimeout = TimeSpan.FromMilliseconds(350),
            HandshakeTimeout = TimeSpan.FromSeconds(5),
        };

        using var silentListener = new TcpListener(IPAddress.Loopback, 0);
        silentListener.Start();
        var port = ((IPEndPoint)silentListener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = new SecureTcpClient(options);

        var rawAcceptTask = silentListener.AcceptTcpClientAsync(cts.Token);
        var clientConnectTask = client.ConnectAsync("127.0.0.1", port, SharedPsk, new PeerId("client-pc"), cts.Token);

        using var silentServerSocket = await rawAcceptTask;
        silentServerSocket.NoDelay = true;
        await using var silentStream = silentServerSocket.GetStream();

        using var _ = await PskEcdhHandshake.RunServerAsync(
            silentStream,
            SharedPsk,
            new PeerId("silent-server"),
            cts.Token);

        await using var clientSession = await clientConnectTask;

        var disconnectedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        clientSession.Disconnected += reason => disconnectedTcs.TrySetResult(reason);

        // silentServerSocket は接続を維持したまま一切 Pong やメッセージを送らない
        var reason = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3), cts.Token);
        Assert.Equal("Heartbeat timeout", reason);
        Assert.False(clientSession.IsConnected);
    }

    [Fact]
    public async Task ConcurrentSendAsync_DeliversAllMessagesWithoutCorruption()
    {
        var options = new TransportOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(2),
            HeartbeatTimeout = TimeSpan.FromSeconds(10),
        };

        await using var server = new SecureTcpServer(IPAddress.Loopback, 0, SharedPsk, new PeerId("host"), options);
        var client = new SecureTcpClient(options);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptTask = server.AcceptSessionAsync(cts.Token);
        var connectTask = client.ConnectAsync("127.0.0.1", server.BoundPort, SharedPsk, new PeerId("client"), cts.Token);

        await using var serverSession = await acceptTask;
        await using var clientSession = await connectTask;

        const int messageCount = 64;
        var sendTasks = Enumerable.Range(0, messageCount)
            .Select(i => clientSession.SendAsync(new MouseMoveRelativeMessage(i, -i), cts.Token))
            .ToArray();

        await Task.WhenAll(sendTasks);

        var received = await ReadExactAsync(serverSession, messageCount, cts.Token);
        var receivedDeltas = received
            .Cast<MouseMoveRelativeMessage>()
            .Select(m => m.DeltaX)
            .OrderBy(x => x)
            .ToArray();

        Assert.Equal(Enumerable.Range(0, messageCount).ToArray(), receivedDeltas);
    }

    private static async Task<List<ProtocolMessage>> ReadExactAsync(
        ITransportSession session,
        int count,
        CancellationToken cancellationToken)
    {
        var results = new List<ProtocolMessage>(count);
        await foreach (var message in session.ReceiveAsync(cancellationToken))
        {
            results.Add(message);
            if (results.Count == count)
            {
                break;
            }
        }

        return results;
    }
}
