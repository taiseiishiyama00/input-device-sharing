using System.Security.Cryptography;
using System.Text;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Clipboard;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Core.Tests.Fakes;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Tests;

public sealed class ClipboardSyncServiceTests : IDisposable
{
    private static readonly PeerId HostId = new("host-1");
    private static readonly PeerId ClientId = new("client-1");

    private readonly string _tempRoot;

    public ClipboardSyncServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ids-clipboard-tests", Guid.NewGuid().ToString("N"));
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
        catch (Exception)
        {
        }
    }

    [Fact]
    public async Task TextSync_AndLoopPrevention_SyncsOnceWithoutEchoLoop()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var hostClipboard = new FakeClipboardProvider { ClearSha256OnEchoedClipboardChanged = true };
        using var clientClipboard = new FakeClipboardProvider { ClearSha256OnEchoedClipboardChanged = true };

        await using var hostSync = new ClipboardSyncService(
            hostClipboard,
            transport.HostSession,
            CreateOptions("host-staging"));
        await using var clientSync = new ClipboardSyncService(
            clientClipboard,
            transport.ClientSession,
            CreateOptions("client-staging"));

        await using var pump = StartBidirectionalPump(transport, hostSync, clientSync);
        hostSync.Start();
        clientSync.Start();

        const string sampleText = "こんにちは、クリップボード同期テスト！";
        hostClipboard.SimulateLocalTextCopy(sampleText);

        await WaitUntilAsync(() => clientSync.ReceivedCount == 1);
        await Task.Delay(120);

        Assert.Equal(1, hostSync.SentCount);
        Assert.Equal(0, hostSync.ReceivedCount);
        Assert.Equal(1, clientSync.ReceivedCount);
        Assert.Equal(0, clientSync.SentCount);

        var applied = Assert.Single(clientClipboard.GetAppliedPayloads());
        Assert.Equal(ClipboardContentKind.Text, applied.Kind);
        Assert.Equal(sampleText, Encoding.UTF8.GetString(applied.Data.Span));

        // ホストから受け取った内容と同じものがクライアント側でエコー発火しても再送信されないこと
        Assert.Empty(transport.ClientSession.GetSentMessages());

        // クライアント側で別のテキストをコピーすれば逆方向へ同期されること
        const string replyText = "クライアントからの返信テキスト";
        clientClipboard.SimulateLocalTextCopy(replyText);

        await WaitUntilAsync(() => hostSync.ReceivedCount == 1);
        await Task.Delay(120);

        Assert.Equal(1, clientSync.SentCount);
        Assert.Equal(1, hostSync.SentCount);
        var hostApplied = Assert.Single(hostClipboard.GetAppliedPayloads());
        Assert.Equal(replyText, Encoding.UTF8.GetString(hostApplied.Data.Span));
    }

    [Fact]
    public async Task PngImageSync_AndOversizeTextOrImage_SkipsOversizeAndIncrementsCounter()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var hostClipboard = new FakeClipboardProvider();
        using var clientClipboard = new FakeClipboardProvider();

        var smallLimitOptions = new ClipboardSyncOptions
        {
            MaxTextOrImageBytes = 1024,
            StagingRootDirectory = CreateStagingDir("oversize-staging"),
        };

        await using var hostSync = new ClipboardSyncService(hostClipboard, transport.HostSession, smallLimitOptions);
        await using var clientSync = new ClipboardSyncService(clientClipboard, transport.ClientSession, smallLimitOptions);

        await using var pump = StartBidirectionalPump(transport, hostSync, clientSync);
        hostSync.Start();
        clientSync.Start();

        // 1. 有効サイズの PNG 画像を同期
        var pngBytes = new byte[512];
        RandomNumberGenerator.Fill(pngBytes);
        hostClipboard.SimulateLocalPngCopy(pngBytes);

        await WaitUntilAsync(() => clientSync.ReceivedCount == 1);
        var appliedPng = Assert.Single(clientClipboard.GetAppliedPayloads());
        Assert.Equal(ClipboardContentKind.PngImage, appliedPng.Kind);
        Assert.Equal(pngBytes, appliedPng.Data.ToArray());

        // 2. 上限超過のテキストと画像をコピー -> スキップされて送信されない
        var oversizeText = new string('A', 2048);
        hostClipboard.SimulateLocalTextCopy(oversizeText);
        await WaitUntilAsync(() => hostSync.SkippedOversizeCount == 1);

        var oversizePng = new byte[2048];
        RandomNumberGenerator.Fill(oversizePng);
        hostClipboard.SimulateLocalPngCopy(oversizePng);
        await WaitUntilAsync(() => hostSync.SkippedOversizeCount == 2);

        await Task.Delay(100);
        Assert.Equal(1, hostSync.SentCount);
        Assert.Equal(1, clientSync.ReceivedCount);
    }

    [Fact]
    public async Task FileDropSync_SingleMultiAndNestedJapaneseFolderWithEmptySubfolder_StagesAccuratelyWithoutLoop()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var hostClipboard = new FakeClipboardProvider { ClearSha256OnEchoedClipboardChanged = true };
        using var clientClipboard = new FakeClipboardProvider { ClearSha256OnEchoedClipboardChanged = true };

        var clientStagingRoot = CreateStagingDir("client-files");
        await using var hostSync = new ClipboardSyncService(
            hostClipboard,
            transport.HostSession,
            new ClipboardSyncOptions
            {
                StagingRootDirectory = CreateStagingDir("host-files"),
                ChunkSizeBytes = ProtocolConstants.DefaultClipboardChunkSize,
            });
        await using var clientSync = new ClipboardSyncService(
            clientClipboard,
            transport.ClientSession,
            new ClipboardSyncOptions
            {
                StagingRootDirectory = clientStagingRoot,
                ChunkSizeBytes = ProtocolConstants.DefaultClipboardChunkSize,
            });

        await using var pump = StartBidirectionalPump(transport, hostSync, clientSync);
        hostSync.Start();
        clientSync.Start();

        var sourceDir = Path.Combine(_tempRoot, "source-files");
        Directory.CreateDirectory(sourceDir);

        // 1. 単一ファイル（64 KiB を跨ぐ約 150 KiB のバイナリ）
        var singleFilePath = Path.Combine(sourceDir, "single_large.bin");
        var singleFileData = CreateDeterministicBytes(150_000, seed: 11);
        await File.WriteAllBytesAsync(singleFilePath, singleFileData);

        hostClipboard.SimulateLocalFileDropCopy([singleFilePath]);
        await WaitUntilAsync(() => clientSync.ReceivedCount == 1);
        await Task.Delay(120);

        Assert.Equal(1, hostSync.SentCount);
        Assert.Equal(0, clientSync.SentCount);
        Assert.Empty(transport.ClientSession.GetSentMessages());

        // 64 KiB チャンクで 3 チャンク以上に分割送信されたことを確認
        var chunksForSingle = transport.HostSession.GetSentMessages()
            .OfType<ClipboardTransferChunkMessage>()
            .ToArray();
        Assert.Equal(3, chunksForSingle.Length);

        var appliedSingle = clientClipboard.GetAppliedPayloads()[0];
        Assert.Equal(ClipboardContentKind.FileDropList, appliedSingle.Kind);
        Assert.NotNull(appliedSingle.FilePaths);
        var stagedSinglePath = Assert.Single(appliedSingle.FilePaths);
        Assert.Equal("single_large.bin", Path.GetFileName(stagedSinglePath));
        Assert.Equal(singleFileData, await File.ReadAllBytesAsync(stagedSinglePath));

        // 2. 複数ファイル + ネストフォルダ（空サブフォルダ・空ファイル・日本語ファイル名を含む）
        var topFilePath = Path.Combine(sourceDir, "トップ資料.txt");
        var topFileBytes = Encoding.UTF8.GetBytes("トップレベルのテキストファイル");
        await File.WriteAllBytesAsync(topFilePath, topFileBytes);

        var folderRoot = Path.Combine(sourceDir, "日本語プロジェクト");
        var nestedSub = Path.Combine(folderRoot, "設計書", "詳細");
        var emptySub = Path.Combine(folderRoot, "空フォルダ");
        Directory.CreateDirectory(nestedSub);
        Directory.CreateDirectory(emptySub);

        var nestedFilePath = Path.Combine(nestedSub, "仕様メモ.bin");
        var nestedFileBytes = CreateDeterministicBytes(135_000, seed: 42);
        await File.WriteAllBytesAsync(nestedFilePath, nestedFileBytes);

        var emptyFilePath = Path.Combine(folderRoot, "empty.txt");
        await File.WriteAllBytesAsync(emptyFilePath, []);

        hostClipboard.SimulateLocalFileDropCopy([topFilePath, folderRoot]);
        await WaitUntilAsync(() => clientSync.ReceivedCount == 2);
        await Task.Delay(120);

        // クライアント側でエコー発火しても送り返されないこと（ループ防止）
        Assert.Equal(2, hostSync.SentCount);
        Assert.Equal(0, clientSync.SentCount);
        Assert.Empty(transport.ClientSession.GetSentMessages());

        var appliedMulti = clientClipboard.GetAppliedPayloads()[1];
        Assert.Equal(ClipboardContentKind.FileDropList, appliedMulti.Kind);
        Assert.NotNull(appliedMulti.FilePaths);
        Assert.Equal(2, appliedMulti.FilePaths.Count);

        var topNames = appliedMulti.FilePaths
            .Select(p => Path.GetFileName(p) ?? string.Empty)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["トップ資料.txt", "日本語プロジェクト"], topNames);

        var stagedTopFile = appliedMulti.FilePaths.Single(p => Path.GetFileName(p) == "トップ資料.txt");
        var stagedFolder = appliedMulti.FilePaths.Single(p => Path.GetFileName(p) == "日本語プロジェクト");

        Assert.Equal(topFileBytes, await File.ReadAllBytesAsync(stagedTopFile));
        Assert.True(Directory.Exists(Path.Combine(stagedFolder, "空フォルダ")));
        Assert.True(File.Exists(Path.Combine(stagedFolder, "empty.txt")));
        Assert.Empty(await File.ReadAllBytesAsync(Path.Combine(stagedFolder, "empty.txt")));
        Assert.Equal(
            nestedFileBytes,
            await File.ReadAllBytesAsync(Path.Combine(stagedFolder, "設計書", "詳細", "仕様メモ.bin")));
    }

    [Fact]
    public async Task FileDropSync_ExceedingMaxFileTotalBytes_SkipsBeforeSendingAnyMessage()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var hostClipboard = new FakeClipboardProvider();

        await using var hostSync = new ClipboardSyncService(
            hostClipboard,
            transport.HostSession,
            new ClipboardSyncOptions
            {
                MaxFileTotalBytes = 10_000,
                StagingRootDirectory = CreateStagingDir("host-oversize-files"),
            });

        hostSync.Start();

        var sourceDir = Path.Combine(_tempRoot, "oversize-src");
        Directory.CreateDirectory(sourceDir);
        var file1 = Path.Combine(sourceDir, "part1.bin");
        var file2 = Path.Combine(sourceDir, "part2.bin");
        await File.WriteAllBytesAsync(file1, new byte[6_000]);
        await File.WriteAllBytesAsync(file2, new byte[5_000]);

        hostClipboard.SimulateLocalFileDropCopy([file1, file2]);
        await WaitUntilAsync(() => hostSync.SkippedOversizeCount == 1);
        await Task.Delay(80);

        Assert.Equal(0, hostSync.SentCount);
        Assert.Empty(transport.HostSession.GetSentMessages());
    }

    [Fact]
    public async Task InboundMaliciousTransferStart_WithPathTraversal_IsRejectedAndCreatesZeroFiles()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var clientClipboard = new FakeClipboardProvider();

        var stagingRoot = CreateStagingDir("malicious-staging");
        await using var clientSync = new ClipboardSyncService(
            clientClipboard,
            transport.ClientSession,
            new ClipboardSyncOptions { StagingRootDirectory = stagingRoot });

        var transferId = Guid.NewGuid();
        var evilStart = new ClipboardTransferStartMessage(
            transferId,
            ClipboardPayloadKind.FileDropList,
            OverallSha256Hex: new string('a', 64),
            TotalBytes: 10,
            Entries:
            [
                new ClipboardFileEntryDescriptor("../evil.txt", 10, IsDirectory: false),
            ]);

        await clientSync.HandleIncomingMessageAsync(evilStart);
        await clientSync.HandleIncomingMessageAsync(
            new ClipboardTransferChunkMessage(transferId, 0, 0, Encoding.UTF8.GetBytes("0123456789")));
        await clientSync.HandleIncomingMessageAsync(
            new ClipboardTransferCompleteMessage(transferId, new string('a', 64)));

        Assert.Equal(0, clientSync.ReceivedCount);
        Assert.Empty(clientClipboard.GetAppliedPayloads());

        // ステージング外にもステージング内にも一切ファイルが作られていないこと
        Assert.False(File.Exists(Path.Combine(stagingRoot, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "evil.txt")));
        Assert.Empty(Directory.GetFileSystemEntries(stagingRoot));
    }

    [Fact]
    public async Task InboundCorruptedSha256OnComplete_IsRejectedAndCleansUpStagingDirectory()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var clientClipboard = new FakeClipboardProvider();

        var stagingRoot = CreateStagingDir("corrupt-staging");
        await using var clientSync = new ClipboardSyncService(
            clientClipboard,
            transport.ClientSession,
            new ClipboardSyncOptions { StagingRootDirectory = stagingRoot });

        var transferId = Guid.NewGuid();
        var wrongSha = new string('f', 64);
        var data = Encoding.UTF8.GetBytes("tampered payload");

        await clientSync.HandleIncomingMessageAsync(new ClipboardTransferStartMessage(
            transferId,
            ClipboardPayloadKind.FileDropList,
            OverallSha256Hex: wrongSha,
            TotalBytes: data.Length,
            Entries:
            [
                new ClipboardFileEntryDescriptor("doc.txt", data.Length, IsDirectory: false),
            ]));

        var transferDir = Path.Combine(stagingRoot, transferId.ToString("N"));
        await clientSync.HandleIncomingMessageAsync(new ClipboardTransferChunkMessage(transferId, 0, 0, data));
        Assert.True(Directory.Exists(transferDir));

        await clientSync.HandleIncomingMessageAsync(new ClipboardTransferCompleteMessage(transferId, wrongSha));

        Assert.Equal(0, clientSync.ReceivedCount);
        Assert.Empty(clientClipboard.GetAppliedPayloads());
        Assert.False(Directory.Exists(transferDir));
    }

    [Fact]
    public async Task InboundCorruptedClipboardUpdate_IsRejectedWithoutApplying()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var clientClipboard = new FakeClipboardProvider();

        await using var clientSync = new ClipboardSyncService(
            clientClipboard,
            transport.ClientSession,
            CreateOptions("corrupt-update-staging"));

        var update = new ClipboardUpdateMessage(
            ClipboardPayloadKind.Text,
            Sha256Hex: new string('0', 64),
            Payload: Encoding.UTF8.GetBytes("hello"));

        await clientSync.HandleIncomingMessageAsync(update);

        Assert.Equal(0, clientSync.ReceivedCount);
        Assert.Empty(clientClipboard.GetAppliedPayloads());
    }

    [Fact]
    public async Task InboundTransferCancel_ClosesStreamAndDeletesPartialStagingDirectory()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var clientClipboard = new FakeClipboardProvider();

        var stagingRoot = CreateStagingDir("cancel-staging");
        await using var clientSync = new ClipboardSyncService(
            clientClipboard,
            transport.ClientSession,
            new ClipboardSyncOptions { StagingRootDirectory = stagingRoot });

        var transferId = Guid.NewGuid();
        await clientSync.HandleIncomingMessageAsync(new ClipboardTransferStartMessage(
            transferId,
            ClipboardPayloadKind.FileDropList,
            OverallSha256Hex: new string('b', 64),
            TotalBytes: 1000,
            Entries:
            [
                new ClipboardFileEntryDescriptor("partial.bin", 1000, IsDirectory: false),
            ]));

        await clientSync.HandleIncomingMessageAsync(
            new ClipboardTransferChunkMessage(transferId, 0, 0, new byte[200]));

        var transferDir = Path.Combine(stagingRoot, transferId.ToString("N"));
        Assert.True(Directory.Exists(transferDir));

        await clientSync.HandleIncomingMessageAsync(
            new ClipboardTransferCancelMessage(transferId, "Cancelled by sender"));

        Assert.False(Directory.Exists(transferDir));
        Assert.Equal(0, clientSync.ReceivedCount);
        Assert.Empty(clientClipboard.GetAppliedPayloads());
    }

    [Fact]
    public async Task RapidLocalCopies_CancelsInFlightFileTransferAndSendsLatestCopy()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var hostClipboard = new FakeClipboardProvider();
        using var clientClipboard = new FakeClipboardProvider();

        await using var hostSync = new ClipboardSyncService(
            hostClipboard,
            transport.HostSession,
            new ClipboardSyncOptions
            {
                StagingRootDirectory = CreateStagingDir("rapid-host"),
                ChunkSizeBytes = 1024,
            });
        await using var clientSync = new ClipboardSyncService(
            clientClipboard,
            transport.ClientSession,
            new ClipboardSyncOptions
            {
                StagingRootDirectory = CreateStagingDir("rapid-client"),
                ChunkSizeBytes = 1024,
            });

        var firstChunkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowProceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        transport.HostSession.OnBeforeSend = msg =>
        {
            if (msg is ClipboardTransferChunkMessage { Offset: 0 })
            {
                firstChunkStarted.TrySetResult();
                allowProceed.Task.Wait(TimeSpan.FromSeconds(3));
            }
        };

        await using var pump = StartBidirectionalPump(transport, hostSync, clientSync);
        hostSync.Start();
        clientSync.Start();

        var sourceFile = Path.Combine(_tempRoot, "big-superseded.bin");
        await File.WriteAllBytesAsync(sourceFile, CreateDeterministicBytes(10 * 1024, seed: 7));

        hostClipboard.SimulateLocalFileDropCopy([sourceFile]);
        await firstChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // 転送途中で新しいテキストコピーが発生 -> 進行中ファイル転送をキャンセルし最新テキストを送る
        hostClipboard.SimulateLocalTextCopy("latest-wins");
        allowProceed.TrySetResult();

        await WaitUntilAsync(() => clientSync.ReceivedCount == 1);

        var applied = Assert.Single(clientClipboard.GetAppliedPayloads());
        Assert.Equal(ClipboardContentKind.Text, applied.Kind);
        Assert.Equal("latest-wins", Encoding.UTF8.GetString(applied.Data.Span));
        Assert.Contains(transport.HostSession.GetSentMessages(), m => m is ClipboardTransferCancelMessage);
    }

    [Fact]
    public async Task StagingRetention_CleansUpOldTransfersBeyondMaxRetainedStagingTransfers()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var hostClipboard = new FakeClipboardProvider();
        using var clientClipboard = new FakeClipboardProvider();

        var clientStagingRoot = CreateStagingDir("retention-client");
        await using var hostSync = new ClipboardSyncService(
            hostClipboard,
            transport.HostSession,
            new ClipboardSyncOptions { StagingRootDirectory = CreateStagingDir("retention-host") });
        await using var clientSync = new ClipboardSyncService(
            clientClipboard,
            transport.ClientSession,
            new ClipboardSyncOptions
            {
                StagingRootDirectory = clientStagingRoot,
                MaxRetainedStagingTransfers = 2,
            });

        await using var pump = StartBidirectionalPump(transport, hostSync, clientSync);
        hostSync.Start();
        clientSync.Start();

        var srcDir = Path.Combine(_tempRoot, "retention-src");
        Directory.CreateDirectory(srcDir);

        for (var i = 0; i < 4; i++)
        {
            var filePath = Path.Combine(srcDir, $"item_{i}.txt");
            await File.WriteAllTextAsync(filePath, $"content-{i}");
            hostClipboard.SimulateLocalFileDropCopy([filePath]);
            var expectedCount = i + 1;
            await WaitUntilAsync(() => clientSync.ReceivedCount == expectedCount);
        }

        var remainingDirs = Directory.GetDirectories(clientStagingRoot);
        Assert.Equal(2, remainingDirs.Length);

        // 最新 2 件のステージングファイルが存在していること
        var applied = clientClipboard.GetAppliedPayloads();
        Assert.True(File.Exists(applied[^1].FilePaths![0]));
        Assert.True(File.Exists(applied[^2].FilePaths![0]));
        Assert.False(File.Exists(applied[0].FilePaths![0]));
        Assert.False(File.Exists(applied[1].FilePaths![0]));
    }

    [Fact]
    public async Task SessionRouters_ForwardClipboardMessagesAndIsolateHandlerExceptionsFromInputRouting()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var capture = new FakeInputCapture();
        var injector = new FakeInputInjector();
        IReadOnlyList<MonitorRect> monitors = [new MonitorRect(0, 0, 1920, 1080, IsPrimary: true)];
        var hostTopology = new FakeDisplayTopologyProvider(monitors);
        var clientTopology = new FakeDisplayTopologyProvider(monitors);

        using var hostClipboard = new FakeClipboardProvider();
        using var clientClipboard = new FakeClipboardProvider();

        await using var hostSync = new ClipboardSyncService(
            hostClipboard,
            transport.HostSession,
            CreateOptions("router-host-staging"));
        await using var clientSync = new ClipboardSyncService(
            clientClipboard,
            transport.ClientSession,
            CreateOptions("router-client-staging"));

        var hostHandlerThrowsOnce = true;
        await using var hostRouter = new HostSessionRouter(
            capture,
            hostTopology,
            transport.HostSession,
            new PeerLinkConfig(ClientId, ScreenEdge.Right),
            reentryCooldown: TimeSpan.Zero,
            additionalMessageHandler: async (msg, ct) =>
            {
                if (hostHandlerThrowsOnce && msg is ClipboardUpdateMessage)
                {
                    hostHandlerThrowsOnce = false;
                    throw new InvalidOperationException("Simulated clipboard handler error");
                }

                await hostSync.HandleIncomingMessageAsync(msg, ct);
            });

        await using var clientRouter = new ClientSessionRouter(
            injector,
            clientTopology,
            transport.ClientSession,
            additionalMessageHandler: (msg, ct) => clientSync.HandleIncomingMessageAsync(msg, ct));

        await clientRouter.StartAsync();
        await hostRouter.StartAsync();
        hostSync.Start();
        clientSync.Start();

        // 1. Host -> Client クリップボード転送（ClientSessionRouter 経由）
        hostClipboard.SimulateLocalTextCopy("via-router-host-to-client");
        await WaitUntilAsync(() => clientSync.ReceivedCount == 1);
        Assert.Equal(
            "via-router-host-to-client",
            Encoding.UTF8.GetString(clientClipboard.GetAppliedPayloads()[0].Data.Span));

        // 2. HostSessionRouter 側の補助ハンドラが例外を投げても、入力ルーティングは継続しロックアウトしない
        clientClipboard.SimulateLocalTextCopy("throws-once-on-host");
        await Task.Delay(100);
        Assert.Equal(RoutingState.LocalActive, hostRouter.CurrentState);
        Assert.True(capture.IsStarted);

        // 次のクライアント -> ホスト同期も正常に通る
        clientClipboard.SimulateLocalTextCopy("succeeds-after-error");
        await WaitUntilAsync(() => hostSync.ReceivedCount == 1);
        Assert.Equal(
            "succeeds-after-error",
            Encoding.UTF8.GetString(hostClipboard.GetAppliedPayloads()[0].Data.Span));

        // 入力ルーティング自体も正常に動作し続けること
        capture.SimulateMouseMove(x: 1919, y: 540);
        await WaitUntilAsync(() => clientRouter.IsReceivingFocus);
        Assert.Equal(RoutingState.RemoteActive, hostRouter.CurrentState);
    }

    [Fact]
    public async Task IsEnabledFalse_IgnoresOutboundAndInboundClipboardSync()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var hostClipboard = new FakeClipboardProvider();
        using var clientClipboard = new FakeClipboardProvider();

        await using var hostSync = new ClipboardSyncService(
            hostClipboard,
            transport.HostSession,
            CreateOptions("disabled-host"));
        await using var clientSync = new ClipboardSyncService(
            clientClipboard,
            transport.ClientSession,
            CreateOptions("disabled-client"));

        hostSync.IsEnabled = false;
        clientSync.IsEnabled = false;
        hostSync.Start();

        hostClipboard.SimulateLocalTextCopy("should-not-send");
        await Task.Delay(80);
        Assert.Empty(transport.HostSession.GetSentMessages());

        var textBytes = Encoding.UTF8.GetBytes("should-not-apply");
        var sha = Convert.ToHexStringLower(SHA256.HashData(textBytes));
        await clientSync.HandleIncomingMessageAsync(
            new ClipboardUpdateMessage(ClipboardPayloadKind.Text, sha, textBytes));

        Assert.Equal(0, clientSync.ReceivedCount);
        Assert.Empty(clientClipboard.GetAppliedPayloads());
    }

    [Fact]
    public async Task DisposeAsync_DuringPartialInboundTransfer_ClosesFileHandlesAndDeletesPartialDir()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var clientClipboard = new FakeClipboardProvider();

        var stagingRoot = CreateStagingDir("dispose-partial-staging");
        var clientSync = new ClipboardSyncService(
            clientClipboard,
            transport.ClientSession,
            new ClipboardSyncOptions { StagingRootDirectory = stagingRoot });

        var transferId = Guid.NewGuid();
        await clientSync.HandleIncomingMessageAsync(new ClipboardTransferStartMessage(
            transferId,
            ClipboardPayloadKind.FileDropList,
            OverallSha256Hex: new string('c', 64),
            TotalBytes: 2048,
            Entries:
            [
                new ClipboardFileEntryDescriptor("open_file.bin", 2048, IsDirectory: false),
            ]));

        await clientSync.HandleIncomingMessageAsync(
            new ClipboardTransferChunkMessage(transferId, 0, 0, new byte[512]));

        var transferDir = Path.Combine(stagingRoot, transferId.ToString("N"));
        Assert.True(Directory.Exists(transferDir));

        await clientSync.DisposeAsync();

        // ハンドルが解放され、未完了ディレクトリが確実に削除されていること
        Assert.False(Directory.Exists(transferDir));
    }

    [Fact]
    public void StagingStore_GetTopLevelStagedPaths_DeduplicatesTopLevelPreservingOrder()
    {
        var stagingRoot = CreateStagingDir("store-toplevel");
        var store = new ClipboardStagingStore(stagingRoot);
        var transferDir = store.CreateTransferDirectory(Guid.NewGuid());

        IReadOnlyList<ClipboardFileEntryDescriptor> entries =
        [
            new("FolderA/sub/x.txt", 10, IsDirectory: false),
            new("root.png", 20, IsDirectory: false),
            new("FolderA/y.txt", 30, IsDirectory: false),
            new("FolderB", 0, IsDirectory: true),
            new("FolderB/nested/z.txt", 40, IsDirectory: false),
        ];

        var topLevel = store.GetTopLevelStagedPaths(transferDir, entries);
        Assert.Equal(
            [
                Path.Combine(transferDir, "FolderA"),
                Path.Combine(transferDir, "root.png"),
                Path.Combine(transferDir, "FolderB"),
            ],
            topLevel);
    }

    private ClipboardSyncOptions CreateOptions(string folderName) => new()
    {
        StagingRootDirectory = CreateStagingDir(folderName),
    };

    private string CreateStagingDir(string folderName)
    {
        var path = Path.Combine(_tempRoot, folderName);
        Directory.CreateDirectory(path);
        return path;
    }

    private static byte[] CreateDeterministicBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static BidirectionalMessagePump StartBidirectionalPump(
        InMemoryTransportSessionPair transport,
        ClipboardSyncService hostSync,
        ClipboardSyncService clientSync) =>
        new(transport, hostSync, clientSync);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException($"Condition was not met within {timeoutMs}ms.");
            }

            await Task.Delay(15);
        }
    }

    private sealed class BidirectionalMessagePump : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _hostPump;
        private readonly Task _clientPump;

        public BidirectionalMessagePump(
            InMemoryTransportSessionPair transport,
            ClipboardSyncService hostSync,
            ClipboardSyncService clientSync)
        {
            var token = _cts.Token;
            _hostPump = Task.Run(async () =>
            {
                try
                {
                    await foreach (var msg in transport.HostSession.ReceiveAsync(token))
                    {
                        await hostSync.HandleIncomingMessageAsync(msg, token);
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });

            _clientPump = Task.Run(async () =>
            {
                try
                {
                    await foreach (var msg in transport.ClientSession.ReceiveAsync(token))
                    {
                        await clientSync.HandleIncomingMessageAsync(msg, token);
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            try
            {
                await Task.WhenAll(_hostPump, _clientPump);
            }
            catch (Exception)
            {
            }

            _cts.Dispose();
        }
    }
}
