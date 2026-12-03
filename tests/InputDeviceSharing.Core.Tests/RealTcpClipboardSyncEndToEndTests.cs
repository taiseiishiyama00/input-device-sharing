using System.Net;
using System.Security.Cryptography;
using System.Text;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Clipboard;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Core.Tests.Fakes;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Core.Tests;

/// <summary>
/// 実暗号化 TCP（PSK-ECDH + AES-256-GCM + ProtocolMessageCodec）上で
/// HostSessionRouter / ClientSessionRouter と双方向 ClipboardSyncService を統合検証するフルスタック E2E テスト。
/// </summary>
public sealed class RealTcpClipboardSyncEndToEndTests : IDisposable
{
    private const string TestPsk = "m2-clipboard-e2e-psk-2026";

    private static readonly IReadOnlyList<MonitorRect> SingleFullHd =
    [
        new MonitorRect(Left: 0, Top: 0, Right: 1920, Bottom: 1080, IsPrimary: true),
    ];

    private readonly string _tempRoot;

    public RealTcpClipboardSyncEndToEndTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ids-m2-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task BidirectionalTextImageAndMultiFileFolderCopy_OverRealEncryptedTcp_WithLoopPrevention()
    {
        var hostPeer = new PeerId("host-clip-e2e");
        var clientPeer = new PeerId("client-clip-e2e");

        string hostStaging = Path.Combine(_tempRoot, "host-staging");
        string clientStaging = Path.Combine(_tempRoot, "client-staging");
        string sourceDir = Path.Combine(_tempRoot, "source-files");
        Directory.CreateDirectory(sourceDir);

        await using var server = new SecureTcpServer(IPAddress.Loopback, 0, TestPsk, clientPeer);
        var connector = new SecureTcpClient();

        var acceptTask = server.AcceptSessionAsync();
        await using var hostSession = await connector.ConnectAsync("127.0.0.1", server.BoundPort, TestPsk, hostPeer);
        await using var clientSession = await acceptTask;

        using var capture = new FakeInputCapture();
        var injector = new FakeInputInjector();
        var hostTopology = new FakeDisplayTopologyProvider(SingleFullHd);
        var clientTopology = new FakeDisplayTopologyProvider(SingleFullHd);

        using var hostClipboard = new FakeClipboardProvider
        {
            RaiseClipboardChangedOnSetContent = true,
            ClearSha256OnEchoedClipboardChanged = true,
        };
        using var clientClipboard = new FakeClipboardProvider
        {
            RaiseClipboardChangedOnSetContent = true,
            ClearSha256OnEchoedClipboardChanged = true,
        };

        await using var hostClipSync = new ClipboardSyncService(
            hostClipboard,
            hostSession,
            new ClipboardSyncOptions { StagingRootDirectory = hostStaging });
        await using var clientClipSync = new ClipboardSyncService(
            clientClipboard,
            clientSession,
            new ClipboardSyncOptions { StagingRootDirectory = clientStaging });

        await using var hostRouter = new HostSessionRouter(
            capture,
            hostTopology,
            hostSession,
            new PeerLinkConfig(clientPeer, ScreenEdge.Right),
            additionalMessageHandler: hostClipSync.HandleIncomingMessageAsync);
        await using var clientRouter = new ClientSessionRouter(
            injector,
            clientTopology,
            clientSession,
            additionalMessageHandler: clientClipSync.HandleIncomingMessageAsync);

        hostClipSync.Start();
        clientClipSync.Start();
        await clientRouter.StartAsync();
        await hostRouter.StartAsync();

        // 1. Host -> Client: 日本語 + 絵文字テキスト同期 + ループ防止
        byte[] textBytes = Encoding.UTF8.GetBytes("こんにちは InputDeviceSharing 🚀");
        hostClipboard.SimulateLocalChange(new ClipboardPayload(
            ClipboardContentKind.Text,
            textBytes,
            Convert.ToHexStringLower(SHA256.HashData(textBytes))));

        await WaitUntilAsync(() => clientClipSync.ReceivedCount == 1);
        Assert.Equal("こんにちは InputDeviceSharing 🚀", Encoding.UTF8.GetString(clientClipboard.GetAppliedPayloads()[^1].Data.Span));

        // 適用時に FakeClipboardProvider が ClipboardChanged を再発火しても再送ループしないこと
        await Task.Delay(80);
        Assert.Equal(0, clientClipSync.SentCount);
        Assert.Equal(0, hostClipSync.ReceivedCount);

        // 2. Client -> Host: PNG 画像バイト列同期
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6];
        clientClipboard.SimulateLocalChange(new ClipboardPayload(
            ClipboardContentKind.PngImage,
            fakePng,
            Convert.ToHexStringLower(SHA256.HashData(fakePng))));

        await WaitUntilAsync(() => hostClipSync.ReceivedCount == 1);
        var appliedPng = hostClipboard.GetAppliedPayloads()[^1];
        Assert.Equal(ClipboardContentKind.PngImage, appliedPng.Kind);
        Assert.True(fakePng.AsSpan().SequenceEqual(appliedPng.Data.Span));

        // 3. Host -> Client: 複数ファイル + 200KiB チャンク分割ファイル + 日本語名サブフォルダ + 空フォルダのコピー
        string topFile = Path.Combine(sourceDir, "単体メモ.txt");
        await File.WriteAllTextAsync(topFile, "トップレベルファイル内容");

        string folderPath = Path.Combine(sourceDir, "設計資料");
        string subDir = Path.Combine(folderPath, "サブフォルダ");
        string emptySubDir = Path.Combine(folderPath, "空フォルダ");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(emptySubDir);

        byte[] largeData = new byte[200 * 1024 + 123]; // 64 KiB x 4 チャンク
        RandomNumberGenerator.Fill(largeData);
        string largeFile = Path.Combine(subDir, "binary-chunked.bin");
        await File.WriteAllBytesAsync(largeFile, largeData);

        hostClipboard.SimulateLocalChange(new ClipboardPayload(
            ClipboardContentKind.FileDropList,
            ReadOnlyMemory<byte>.Empty,
            string.Empty,
            [topFile, folderPath]));

        await WaitUntilAsync(() => clientClipSync.ReceivedCount == 2);

        var receivedFilesPayload = clientClipboard.GetAppliedPayloads()[^1];
        Assert.Equal(ClipboardContentKind.FileDropList, receivedFilesPayload.Kind);
        Assert.NotNull(receivedFilesPayload.FilePaths);
        Assert.Equal(2, receivedFilesPayload.FilePaths.Count);

        string stagedTopFile = receivedFilesPayload.FilePaths.Single(p => Path.GetFileName(p) == "単体メモ.txt");
        string stagedFolder = receivedFilesPayload.FilePaths.Single(p => Path.GetFileName(p) == "設計資料");

        Assert.True(File.Exists(stagedTopFile));
        Assert.Equal("トップレベルファイル内容", await File.ReadAllTextAsync(stagedTopFile));
        Assert.True(Directory.Exists(Path.Combine(stagedFolder, "空フォルダ")));

        string stagedLargeFile = Path.Combine(stagedFolder, "サブフォルダ", "binary-chunked.bin");
        Assert.True(File.Exists(stagedLargeFile));
        Assert.Equal(largeData, await File.ReadAllBytesAsync(stagedLargeFile));

        // 受信展開による再送ループが起きていないこと
        await Task.Delay(80);
        Assert.Equal(1, clientClipSync.SentCount); // 先ほどの PNG 送信 1 件のみ

        // 4. Client -> Host: 逆方向のファイルコピーも動作すること
        string reverseFile = Path.Combine(sourceDir, "reply.txt");
        await File.WriteAllTextAsync(reverseFile, "子PCからの返信ファイル");

        clientClipboard.SimulateLocalChange(new ClipboardPayload(
            ClipboardContentKind.FileDropList,
            ReadOnlyMemory<byte>.Empty,
            string.Empty,
            [reverseFile]));

        await WaitUntilAsync(() => hostClipSync.ReceivedCount == 2);
        var hostReceived = hostClipboard.GetAppliedPayloads()[^1];
        Assert.Equal(ClipboardContentKind.FileDropList, hostReceived.Kind);
        Assert.Single(hostReceived.FilePaths!);
        Assert.Equal("子PCからの返信ファイル", await File.ReadAllTextAsync(hostReceived.FilePaths![0]));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("実 TCP クリップボード E2E テストの待機がタイムアウトしました。");
            }

            await Task.Delay(15);
        }
    }
}
