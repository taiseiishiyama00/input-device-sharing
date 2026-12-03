using System.Net;
using System.Security.Cryptography;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Audio;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Core.Tests.Fakes;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Core.Tests;

/// <summary>
/// 実暗号化 TCP（PSK-ECDH + AudioGate 制御）＋ 実暗号化 UDP（AES-256-GCM メディアチャネル）上で
/// HostSessionRouter / ClientSessionRouter / HostAudioSender / ClientAudioReceiver を結合検証するフルスタック E2E テスト。
/// </summary>
public sealed class RealTcpUdpAudioEndToEndTests
{
    private const string TestPsk = "m3-audio-e2e-psk-2026";

    private static readonly IReadOnlyList<MonitorRect> SingleFullHd =
    [
        new MonitorRect(Left: 0, Top: 0, Right: 1920, Bottom: 1080, IsPrimary: true),
    ];

    [Fact]
    public async Task CursorLinkedAndPinnedMicrophoneSharing_OverRealEncryptedTcpAndUdp()
    {
        var hostPeer = new PeerId("host-audio-e2e");
        var clientPeer = new PeerId("client-audio-e2e");

        await using var tcpServer = new SecureTcpServer(IPAddress.Loopback, 0, TestPsk, clientPeer);
        var tcpClient = new SecureTcpClient();

        var acceptTask = tcpServer.AcceptSessionAsync();
        await using var hostSession = (SecureTcpSession)await tcpClient.ConnectAsync("127.0.0.1", tcpServer.BoundPort, TestPsk, hostPeer);
        await using var clientSession = (SecureTcpSession)await acceptTask;

        byte[] hostUdpKey = new byte[AesGcmMediaPacketCipher.KeySize];
        byte[] clientUdpKey = new byte[AesGcmMediaPacketCipher.KeySize];
        hostSession.CopyUdpMediaKey(hostUdpKey);
        clientSession.CopyUdpMediaKey(clientUdpKey);

        await using var clientUdp = new SecureUdpMediaTransport(
            IPAddress.Loopback,
            bindPort: 0,
            sessionId: clientSession.SessionId,
            udpMediaKey: clientUdpKey);
        await using var hostUdp = new SecureUdpMediaTransport(
            IPAddress.Loopback,
            bindPort: 0,
            sessionId: hostSession.SessionId,
            udpMediaKey: hostUdpKey,
            remoteEndPoint: new IPEndPoint(IPAddress.Loopback, clientUdp.BoundPort));

        CryptographicOperations.ZeroMemory(hostUdpKey);
        CryptographicOperations.ZeroMemory(clientUdpKey);

        using var capture = new FakeInputCapture();
        var injector = new FakeInputInjector();
        var hostTopology = new FakeDisplayTopologyProvider(SingleFullHd);
        var clientTopology = new FakeDisplayTopologyProvider(SingleFullHd);

        await using var mediaSource = new FakeMediaSource();
        await using var mediaSink = new FakeMediaSink();
        var codec = new PcmS16LeCodec();

        await using var hostAudio = new HostAudioSender(
            mediaSource,
            hostUdp,
            hostSession,
            codec,
            clientPeer,
            hostSession.SessionId);
        await using var clientAudio = new ClientAudioReceiver(
            clientUdp,
            mediaSink,
            codec,
            playoutInterval: TimeSpan.FromMilliseconds(5));

        await using var hostRouter = new HostSessionRouter(
            capture,
            hostTopology,
            hostSession,
            new PeerLinkConfig(clientPeer, ScreenEdge.Right),
            reentryCooldown: TimeSpan.Zero,
            emitAudioGateMessages: false);
        await using var clientRouter = new ClientSessionRouter(
            injector,
            clientTopology,
            clientSession,
            additionalMessageHandler: clientAudio.HandleControlMessageAsync);

        hostRouter.StateChanged += (state, peer) => hostAudio.SetRoutingState(state, peer);

        await clientAudio.StartAsync("fake-vb-cable");
        await hostAudio.StartAsync("fake-host-mic");
        await clientRouter.StartAsync();
        await hostRouter.StartAsync();
        hostAudio.SetRoutingState(hostRouter.CurrentState, hostRouter.ActiveRemotePeerId);

        byte[] voiceFrame = CreateNonZeroAudioFrame(0x42);

        // 1. FollowCursor + LocalActive: 音声フレームを流しても子 PC へは一切送信されず無音のみ出力
        for (int i = 0; i < 6; i++)
        {
            mediaSource.PushFrame(voiceFrame);
        }

        await WaitUntilAsync(() => mediaSink.SilenceFrameCount >= 2);
        Assert.Equal(0, hostAudio.SentFramesCount);
        Assert.Equal(0, mediaSink.NonZeroWrittenFrameCount);

        // 2. カーソルが右端を越えて子 PC へ移動 -> 暗号化 AudioGate(true) & UDP 音声到着 -> 非ゼロ音声出力
        capture.SimulateMouseMove(x: 1919, y: 540);
        await WaitUntilAsync(() => hostAudio.IsStreaming && clientRouter.IsReceivingFocus);

        for (int i = 0; i < 10; i++)
        {
            mediaSource.PushFrame(voiceFrame);
            await Task.Delay(6);
        }

        await WaitUntilAsync(() => mediaSink.NonZeroWrittenFrameCount >= 3);
        Assert.True(hostAudio.SentFramesCount >= 5);
        Assert.True(clientAudio.ReceivedFramesCount >= 5);

        // 3. カーソルが親 PC へ戻る -> 暗号化 AudioGate(false) -> 即座に無音へ復帰
        capture.SimulateMouseMove(x: 960, y: 540, deltaX: -50, deltaY: 0);
        await WaitUntilAsync(() => !hostAudio.IsStreaming && !clientAudio.IsGateActive);

        long sentBeforeLocal = hostAudio.SentFramesCount;
        long silenceBeforeLocal = mediaSink.SilenceFrameCount;
        for (int i = 0; i < 5; i++)
        {
            mediaSource.PushFrame(voiceFrame);
        }

        await WaitUntilAsync(() => mediaSink.SilenceFrameCount > silenceBeforeLocal + 2);
        Assert.Equal(sentBeforeLocal, hostAudio.SentFramesCount);

        // 4. PinToClient: 親 PC にカーソルがあっても常時 UDP 送信される
        hostAudio.SetMode(AudioRoutingMode.PinToClient);
        Assert.True(hostAudio.IsStreaming);
        long nonZeroBeforePin = mediaSink.NonZeroWrittenFrameCount;

        for (int i = 0; i < 10; i++)
        {
            mediaSource.PushFrame(voiceFrame);
            await Task.Delay(6);
        }

        await WaitUntilAsync(() => mediaSink.NonZeroWrittenFrameCount >= nonZeroBeforePin + 3);

        // 5. PinToHost: カーソルが子 PC にあっても強制ミュート（無音維持）
        capture.SimulateMouseMove(x: 1919, y: 540);
        await WaitUntilAsync(() => clientRouter.IsReceivingFocus);

        hostAudio.SetMode(AudioRoutingMode.PinToHost);
        await WaitUntilAsync(() => !hostAudio.IsStreaming && !clientAudio.IsGateActive);
        long sentBeforeMute = hostAudio.SentFramesCount;

        for (int i = 0; i < 5; i++)
        {
            mediaSource.PushFrame(voiceFrame);
        }

        await Task.Delay(40);
        Assert.Equal(sentBeforeMute, hostAudio.SentFramesCount);
    }

    private static byte[] CreateNonZeroAudioFrame(byte pattern)
    {
        var frame = new byte[ProtocolConstants.DefaultAudioFrameBytes];
        Array.Fill(frame, pattern);
        return frame;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("実 TCP+UDP 音声 E2E テストの条件待機がタイムアウトしました。");
            }

            await Task.Delay(10);
        }
    }
}
