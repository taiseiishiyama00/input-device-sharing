using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Core.Clipboard;

/// <summary>
/// ホスト・クライアント間でテキスト・PNG 画像・ファイル／フォルダコピーを双方向同期するサービス。
/// ループ防止（SHA-256＋ステージング領域判定）、サイズ上限スキップ、チャンク転送、整合性検証を担う。
/// </summary>
public sealed class ClipboardSyncService : IAsyncDisposable
{
    private readonly IClipboardProvider _clipboardProvider;
    private readonly ITransportSession _session;
    private readonly ClipboardSyncOptions _options;
    private readonly ClipboardStagingStore _stagingStore;
    private readonly Lock _stateLock = new();
    private readonly Lock _outboundLock = new();
    private readonly SemaphoreSlim _inboundGate = new(1, 1);
    private readonly Channel<ClipboardPayload> _outboundChannel = Channel.CreateBounded<ClipboardPayload>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

    private CancellationTokenSource? _serviceCts;
    private CancellationTokenSource? _currentOutboundItemCts;
    private Task? _outboundWorkerTask;
    private InboundTransferState? _activeInboundTransfer;

    private string? _lastAppliedRemoteSha256;
    private string? _lastAppliedStagedDirectory;
    private string _lastActivitySummary = "Idle";
    private long _sentCount;
    private long _receivedCount;
    private long _skippedOversizeCount;
    private int _isEnabled = 1;
    private bool _started;
    private int _disposed;

    public ClipboardSyncService(
        IClipboardProvider clipboardProvider,
        ITransportSession session,
        ClipboardSyncOptions? options = null)
    {
        _clipboardProvider = clipboardProvider ?? throw new ArgumentNullException(nameof(clipboardProvider));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _options = options ?? new ClipboardSyncOptions();

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaxTextOrImageBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaxFileTotalBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.ChunkSizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(_options.MaxRetainedStagingTransfers);
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.StagingRootDirectory);

        _stagingStore = new ClipboardStagingStore(_options.StagingRootDirectory);
    }

    public bool IsEnabled
    {
        get => Volatile.Read(ref _isEnabled) != 0;
        set => Volatile.Write(ref _isEnabled, value ? 1 : 0);
    }

    public long SentCount => Interlocked.Read(ref _sentCount);

    public long ReceivedCount => Interlocked.Read(ref _receivedCount);

    public long SkippedOversizeCount => Interlocked.Read(ref _skippedOversizeCount);

    public string LastActivitySummary
    {
        get
        {
            lock (_stateLock)
            {
                return _lastActivitySummary;
            }
        }
    }

    public event Action<string>? ActivityChanged;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        CancellationToken workerToken;
        lock (_stateLock)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _serviceCts = new CancellationTokenSource();
            workerToken = _serviceCts.Token;
        }

        _clipboardProvider.ClipboardChanged += OnLocalClipboardChanged;

        try
        {
            _clipboardProvider.Start();
        }
        catch
        {
            _clipboardProvider.ClipboardChanged -= OnLocalClipboardChanged;
            lock (_stateLock)
            {
                _started = false;
                _serviceCts?.Dispose();
                _serviceCts = null;
            }

            throw;
        }

        _outboundWorkerTask = Task.Run(() => RunOutboundLoopAsync(workerToken), CancellationToken.None);
    }

    public async Task HandleIncomingMessageAsync(
        ProtocolMessage message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (message is not (ClipboardUpdateMessage
            or ClipboardTransferStartMessage
            or ClipboardTransferChunkMessage
            or ClipboardTransferCompleteMessage
            or ClipboardTransferCancelMessage))
        {
            return;
        }

        await _inboundGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (!IsEnabled)
            {
                await AbortActiveInboundTransferAsync().ConfigureAwait(false);
                return;
            }

            switch (message)
            {
                case ClipboardUpdateMessage update:
                    await HandleIncomingUpdateAsync(update, cancellationToken).ConfigureAwait(false);
                    break;

                case ClipboardTransferStartMessage start:
                    await HandleIncomingTransferStartAsync(start).ConfigureAwait(false);
                    break;

                case ClipboardTransferChunkMessage chunk:
                    await HandleIncomingTransferChunkAsync(chunk, cancellationToken).ConfigureAwait(false);
                    break;

                case ClipboardTransferCompleteMessage complete:
                    await HandleIncomingTransferCompleteAsync(complete, cancellationToken).ConfigureAwait(false);
                    break;

                case ClipboardTransferCancelMessage cancel:
                    await HandleIncomingTransferCancelAsync(cancel).ConfigureAwait(false);
                    break;
            }
        }
        finally
        {
            _inboundGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _clipboardProvider.ClipboardChanged -= OnLocalClipboardChanged;
        SafeStopClipboardProvider();

        _outboundChannel.Writer.TryComplete();

        CancelCurrentOutboundItem();

        CancellationTokenSource? serviceCts;
        lock (_stateLock)
        {
            serviceCts = _serviceCts;
            _serviceCts = null;
        }

        if (serviceCts is not null)
        {
            try
            {
                await serviceCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (_outboundWorkerTask is not null)
        {
            try
            {
                await _outboundWorkerTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        await _inboundGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await AbortActiveInboundTransferAsync().ConfigureAwait(false);
        }
        finally
        {
            _inboundGate.Release();
        }

        serviceCts?.Dispose();
        _inboundGate.Dispose();
    }

    private void OnLocalClipboardChanged(ClipboardPayload payload)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsEnabled)
        {
            return;
        }

        if (IsSuppressedByLoopPreventionFast(payload))
        {
            return;
        }

        lock (_outboundLock)
        {
            _outboundChannel.Writer.TryWrite(payload);
            try
            {
                _currentOutboundItemCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task RunOutboundLoopAsync(CancellationToken serviceToken)
    {
        try
        {
            await foreach (var payload in _outboundChannel.Reader.ReadAllAsync(serviceToken).ConfigureAwait(false))
            {
                if (!IsEnabled || !_session.IsConnected)
                {
                    continue;
                }

                CancellationTokenSource itemCts;
                lock (_outboundLock)
                {
                    itemCts = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
                    _currentOutboundItemCts = itemCts;
                }

                try
                {
                    await ProcessOutboundPayloadAsync(payload, itemCts.Token, serviceToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (serviceToken.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    // 新しいコピーにより上書きキャンセルされた。次の最新要素を処理する。
                }
                catch (Exception)
                {
                    // セッション切断や一時的なファイル読み取り失敗でワーカーを停止させない。
                }
                finally
                {
                    lock (_outboundLock)
                    {
                        if (ReferenceEquals(_currentOutboundItemCts, itemCts))
                        {
                            _currentOutboundItemCts = null;
                        }
                    }

                    itemCts.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (serviceToken.IsCancellationRequested)
        {
        }
    }

    private async Task ProcessOutboundPayloadAsync(
        ClipboardPayload payload,
        CancellationToken itemToken,
        CancellationToken serviceToken)
    {
        switch (payload.Kind)
        {
            case ClipboardContentKind.Text:
            case ClipboardContentKind.PngImage:
                await SendTextOrImageAsync(payload, itemToken).ConfigureAwait(false);
                break;

            case ClipboardContentKind.FileDropList:
                await SendFileDropListAsync(payload, itemToken, serviceToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task SendTextOrImageAsync(ClipboardPayload payload, CancellationToken cancellationToken)
    {
        if (payload.Data.Length > _options.MaxTextOrImageBytes)
        {
            Interlocked.Increment(ref _skippedOversizeCount);
            UpdateActivity(
                $"Skipped oversize {payload.Kind} ({payload.Data.Length} bytes > {_options.MaxTextOrImageBytes} bytes)");
            return;
        }

        var sha256Hex = string.IsNullOrWhiteSpace(payload.Sha256Hex)
            ? ComputeSha256Hex(payload.Data.Span)
            : payload.Sha256Hex.ToLowerInvariant();

        if (MatchesLastAppliedRemoteSha256(sha256Hex))
        {
            return;
        }

        var protocolKind = payload.Kind == ClipboardContentKind.Text
            ? ClipboardPayloadKind.Text
            : ClipboardPayloadKind.PngImage;

        var message = new ClipboardUpdateMessage(protocolKind, sha256Hex, payload.Data);
        await _session.SendAsync(message, cancellationToken).ConfigureAwait(false);

        ClearLastAppliedRemote();
        Interlocked.Increment(ref _sentCount);
        UpdateActivity($"Sent {payload.Kind} ({payload.Data.Length} bytes)");
    }

    private async Task SendFileDropListAsync(
        ClipboardPayload payload,
        CancellationToken itemToken,
        CancellationToken serviceToken)
    {
        var filePaths = payload.FilePaths;
        if (filePaths is null || filePaths.Count == 0)
        {
            return;
        }

        if (AreAllPathsInsideLastAppliedStagedDirectory(filePaths))
        {
            return;
        }

        var scanResult = ScanSourcePaths(filePaths, itemToken);
        if (scanResult.IsOversize)
        {
            Interlocked.Increment(ref _skippedOversizeCount);
            UpdateActivity(
                $"Skipped oversize file drop ({scanResult.TotalBytes} bytes > {_options.MaxFileTotalBytes} bytes)");
            return;
        }

        if (scanResult.Entries.Count == 0)
        {
            return;
        }

        var hashResult = await ComputeOverallSha256Async(
            scanResult.Entries,
            _options.ChunkSizeBytes,
            _options.MaxFileTotalBytes,
            itemToken).ConfigureAwait(false);

        if (hashResult.IsOversize)
        {
            Interlocked.Increment(ref _skippedOversizeCount);
            UpdateActivity(
                $"Skipped oversize file drop ({hashResult.TotalBytes} bytes > {_options.MaxFileTotalBytes} bytes)");
            return;
        }

        if (MatchesLastAppliedRemoteSha256(hashResult.Sha256Hex))
        {
            return;
        }

        var transferId = Guid.NewGuid();
        var descriptors = scanResult.Entries.Select(e => e.Descriptor).ToArray();
        var transferStarted = false;

        try
        {
            var startMessage = new ClipboardTransferStartMessage(
                transferId,
                ClipboardPayloadKind.FileDropList,
                hashResult.Sha256Hex,
                scanResult.TotalBytes,
                descriptors);

            await _session.SendAsync(startMessage, itemToken).ConfigureAwait(false);
            transferStarted = true;

            var buffer = ArrayPool<byte>.Shared.Rent(_options.ChunkSizeBytes);
            try
            {
                for (var entryIndex = 0; entryIndex < scanResult.Entries.Count; entryIndex++)
                {
                    var entry = scanResult.Entries[entryIndex];
                    if (entry.Descriptor.IsDirectory || entry.Descriptor.SizeBytes == 0)
                    {
                        continue;
                    }

                    await using var stream = new FileStream(
                        entry.FullPath,
                        new FileStreamOptions
                        {
                            Mode = FileMode.Open,
                            Access = FileAccess.Read,
                            Share = FileShare.Read,
                            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                            BufferSize = Math.Min(_options.ChunkSizeBytes, 64 * 1024),
                        });

                    long offset = 0;
                    var remaining = entry.Descriptor.SizeBytes;
                    while (remaining > 0)
                    {
                        itemToken.ThrowIfCancellationRequested();

                        var toRead = (int)Math.Min(_options.ChunkSizeBytes, remaining);
                        var bytesRead = await stream
                            .ReadAsync(buffer.AsMemory(0, toRead), itemToken)
                            .ConfigureAwait(false);

                        if (bytesRead == 0)
                        {
                            throw new IOException($"送信中にファイルサイズが減少しました: '{entry.Descriptor.RelativePath}'");
                        }

                        var chunkCopy = buffer.AsSpan(0, bytesRead).ToArray();
                        var chunkMessage = new ClipboardTransferChunkMessage(
                            transferId,
                            entryIndex,
                            offset,
                            chunkCopy);

                        await _session.SendAsync(chunkMessage, itemToken).ConfigureAwait(false);

                        offset += bytesRead;
                        remaining -= bytesRead;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            var completeMessage = new ClipboardTransferCompleteMessage(transferId, hashResult.Sha256Hex);
            await _session.SendAsync(completeMessage, itemToken).ConfigureAwait(false);
            transferStarted = false;

            ClearLastAppliedRemote();
            Interlocked.Increment(ref _sentCount);
            UpdateActivity($"Sent {descriptors.Length} file entry(ies) ({scanResult.TotalBytes} bytes)");
        }
        catch (OperationCanceledException) when (itemToken.IsCancellationRequested && !serviceToken.IsCancellationRequested)
        {
            if (transferStarted)
            {
                await TrySendCancelAsync(transferId, "Superseded by newer clipboard copy", serviceToken)
                    .ConfigureAwait(false);
                UpdateActivity("Cancelled superseded clipboard file transfer");
            }

            throw;
        }
        catch (Exception ex) when (transferStarted && !serviceToken.IsCancellationRequested)
        {
            await TrySendCancelAsync(transferId, ex.Message, serviceToken).ConfigureAwait(false);
            UpdateActivity($"Failed clipboard file transfer: {ex.Message}");
        }
    }

    private async Task HandleIncomingUpdateAsync(
        ClipboardUpdateMessage update,
        CancellationToken cancellationToken)
    {
        if (update.Kind is not (ClipboardPayloadKind.Text or ClipboardPayloadKind.PngImage))
        {
            return;
        }

        if (update.Payload.Length > _options.MaxTextOrImageBytes)
        {
            Interlocked.Increment(ref _skippedOversizeCount);
            UpdateActivity(
                $"Rejected oversize incoming {update.Kind} ({update.Payload.Length} bytes > {_options.MaxTextOrImageBytes} bytes)");
            return;
        }

        var actualSha256 = ComputeSha256Hex(update.Payload.Span);
        if (string.IsNullOrWhiteSpace(update.Sha256Hex) ||
            !string.Equals(actualSha256, update.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            UpdateActivity($"Rejected corrupted incoming {update.Kind} (SHA-256 mismatch)");
            return;
        }

        var contentKind = update.Kind == ClipboardPayloadKind.Text
            ? ClipboardContentKind.Text
            : ClipboardContentKind.PngImage;

        var (previousSha, previousDir) = SetLastAppliedRemote(actualSha256, stagedDirectory: null);
        try
        {
            var payload = new ClipboardPayload(contentKind, update.Payload, actualSha256);
            await _clipboardProvider.SetContentAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            SetLastAppliedRemote(previousSha, previousDir);
            throw;
        }

        Interlocked.Increment(ref _receivedCount);
        UpdateActivity($"Received {contentKind} ({update.Payload.Length} bytes)");
    }

    private async Task HandleIncomingTransferStartAsync(ClipboardTransferStartMessage start)
    {
        await AbortActiveInboundTransferAsync().ConfigureAwait(false);

        if (start.TransferId == Guid.Empty ||
            start.Kind != ClipboardPayloadKind.FileDropList ||
            start.Entries is null ||
            start.Entries.Count == 0 ||
            string.IsNullOrWhiteSpace(start.OverallSha256Hex) ||
            start.TotalBytes < 0)
        {
            UpdateActivity("Rejected invalid clipboard transfer start metadata");
            return;
        }

        if (start.TotalBytes > _options.MaxFileTotalBytes)
        {
            Interlocked.Increment(ref _skippedOversizeCount);
            UpdateActivity(
                $"Rejected oversize incoming file transfer ({start.TotalBytes} bytes > {_options.MaxFileTotalBytes} bytes)");
            return;
        }

        var plannedTransferDirectory = Path.Combine(_stagingStore.RootDirectory, start.TransferId.ToString("N"));
        var normalizedEntries = new InboundEntryState[start.Entries.Count];
        var seenPaths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        long sumEntryBytes = 0;

        try
        {
            for (var i = 0; i < start.Entries.Count; i++)
            {
                var raw = start.Entries[i];
                if (raw is null || raw.SizeBytes < 0 || (raw.IsDirectory && raw.SizeBytes != 0))
                {
                    UpdateActivity("Rejected clipboard transfer with invalid entry descriptor");
                    return;
                }

                var normalizedRelativePath = ClipboardPathSanitizer.NormalizeAndValidateRelativePath(raw.RelativePath);
                if (!seenPaths.Add(normalizedRelativePath))
                {
                    UpdateActivity($"Rejected clipboard transfer with duplicate path '{normalizedRelativePath}'");
                    return;
                }

                var stagedPath = ClipboardPathSanitizer.ResolveSafeStagingPath(
                    plannedTransferDirectory,
                    normalizedRelativePath);

                sumEntryBytes = checked(sumEntryBytes + raw.SizeBytes);
                if (sumEntryBytes > _options.MaxFileTotalBytes)
                {
                    Interlocked.Increment(ref _skippedOversizeCount);
                    UpdateActivity("Rejected oversize incoming file transfer entries");
                    return;
                }

                var normalizedDescriptor = raw with { RelativePath = normalizedRelativePath };
                normalizedEntries[i] = new InboundEntryState(normalizedDescriptor, stagedPath);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException)
        {
            UpdateActivity($"Rejected unsafe clipboard transfer start: {ex.Message}");
            return;
        }

        if (sumEntryBytes != start.TotalBytes)
        {
            UpdateActivity("Rejected clipboard transfer: TotalBytes does not match sum of entry sizes");
            return;
        }

        var transferDirectory = _stagingStore.CreateTransferDirectory(start.TransferId);
        try
        {
            foreach (var entry in normalizedEntries)
            {
                if (entry.Descriptor.IsDirectory)
                {
                    Directory.CreateDirectory(entry.StagedPath);
                    continue;
                }

                var parentDir = Path.GetDirectoryName(entry.StagedPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                if (entry.Descriptor.SizeBytes == 0)
                {
                    using (File.Create(entry.StagedPath))
                    {
                    }
                }
            }

            _activeInboundTransfer = new InboundTransferState(
                start.TransferId,
                transferDirectory,
                start.OverallSha256Hex.ToLowerInvariant(),
                start.TotalBytes,
                normalizedEntries);

            UpdateActivity(
                $"Receiving {normalizedEntries.Length} file entry(ies) ({start.TotalBytes} bytes)");
        }
        catch (Exception ex)
        {
            _stagingStore.DeleteTransferDirectory(transferDirectory);
            UpdateActivity($"Failed to initialize clipboard staging directory: {ex.Message}");
        }
    }

    private async Task HandleIncomingTransferChunkAsync(
        ClipboardTransferChunkMessage chunk,
        CancellationToken cancellationToken)
    {
        var transfer = _activeInboundTransfer;
        if (transfer is null || transfer.TransferId != chunk.TransferId)
        {
            return;
        }

        if (chunk.EntryIndex < 0 || chunk.EntryIndex >= transfer.Entries.Length)
        {
            await AbortActiveInboundTransferAsync().ConfigureAwait(false);
            UpdateActivity("Rejected clipboard transfer chunk with out-of-range EntryIndex");
            return;
        }

        var entry = transfer.Entries[chunk.EntryIndex];
        if (entry.Descriptor.IsDirectory ||
            chunk.Offset != entry.ReceivedBytes ||
            chunk.Data.Length < 0 ||
            entry.ReceivedBytes + chunk.Data.Length > entry.Descriptor.SizeBytes ||
            transfer.TotalReceivedBytes + chunk.Data.Length > transfer.ExpectedTotalBytes ||
            transfer.TotalReceivedBytes + chunk.Data.Length > _options.MaxFileTotalBytes)
        {
            await AbortActiveInboundTransferAsync().ConfigureAwait(false);
            UpdateActivity("Rejected invalid or oversize clipboard transfer chunk");
            return;
        }

        if (chunk.Data.Length == 0)
        {
            return;
        }

        try
        {
            var stream = await transfer.GetOrOpenWriteStreamAsync(chunk.EntryIndex).ConfigureAwait(false);
            await stream.WriteAsync(chunk.Data, cancellationToken).ConfigureAwait(false);
            entry.ReceivedBytes += chunk.Data.Length;
            transfer.TotalReceivedBytes += chunk.Data.Length;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await AbortActiveInboundTransferAsync().ConfigureAwait(false);
            UpdateActivity($"Failed writing clipboard chunk: {ex.Message}");
        }
    }

    private async Task HandleIncomingTransferCompleteAsync(
        ClipboardTransferCompleteMessage complete,
        CancellationToken cancellationToken)
    {
        var transfer = _activeInboundTransfer;
        if (transfer is null || transfer.TransferId != complete.TransferId)
        {
            return;
        }

        _activeInboundTransfer = null;

        try
        {
            await transfer.CloseActiveStreamAsync().ConfigureAwait(false);

            if (transfer.TotalReceivedBytes != transfer.ExpectedTotalBytes ||
                string.IsNullOrWhiteSpace(complete.OverallSha256Hex) ||
                !string.Equals(
                    complete.OverallSha256Hex,
                    transfer.ExpectedOverallSha256Hex,
                    StringComparison.OrdinalIgnoreCase))
            {
                _stagingStore.DeleteTransferDirectory(transfer.TransferDirectory);
                UpdateActivity("Rejected clipboard transfer: size or SHA-256 metadata mismatch");
                return;
            }

            foreach (var entry in transfer.Entries)
            {
                if (!entry.Descriptor.IsDirectory && entry.ReceivedBytes != entry.Descriptor.SizeBytes)
                {
                    _stagingStore.DeleteTransferDirectory(transfer.TransferDirectory);
                    UpdateActivity("Rejected incomplete clipboard transfer entry");
                    return;
                }
            }

            var hashInputs = transfer.Entries
                .Select(e => new ScannedEntry(e.Descriptor, e.StagedPath))
                .ToArray();

            var hashResult = await ComputeOverallSha256Async(
                hashInputs,
                _options.ChunkSizeBytes,
                _options.MaxFileTotalBytes,
                cancellationToken).ConfigureAwait(false);

            if (hashResult.IsOversize ||
                !string.Equals(
                    hashResult.Sha256Hex,
                    complete.OverallSha256Hex,
                    StringComparison.OrdinalIgnoreCase))
            {
                _stagingStore.DeleteTransferDirectory(transfer.TransferDirectory);
                UpdateActivity("Rejected clipboard transfer: overall SHA-256 verification failed");
                return;
            }

            var descriptors = transfer.Entries.Select(e => e.Descriptor).ToArray();
            var topLevelPaths = _stagingStore.GetTopLevelStagedPaths(transfer.TransferDirectory, descriptors);

            var (previousSha, previousDir) = SetLastAppliedRemote(hashResult.Sha256Hex, transfer.TransferDirectory);
            try
            {
                var payload = new ClipboardPayload(
                    ClipboardContentKind.FileDropList,
                    ReadOnlyMemory<byte>.Empty,
                    hashResult.Sha256Hex,
                    topLevelPaths);

                await _clipboardProvider.SetContentAsync(payload, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                SetLastAppliedRemote(previousSha, previousDir);
                throw;
            }

            _stagingStore.CleanupOldTransfers(_options.MaxRetainedStagingTransfers, keepTransferId: transfer.TransferId);
            Interlocked.Increment(ref _receivedCount);
            UpdateActivity(
                $"Received {descriptors.Length} file entry(ies) ({transfer.TotalReceivedBytes} bytes)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await transfer.CloseActiveStreamAsync().ConfigureAwait(false);
            _stagingStore.DeleteTransferDirectory(transfer.TransferDirectory);
            UpdateActivity($"Failed completing clipboard transfer: {ex.Message}");
        }
    }

    private async Task HandleIncomingTransferCancelAsync(ClipboardTransferCancelMessage cancel)
    {
        var transfer = _activeInboundTransfer;
        if (transfer is null || transfer.TransferId != cancel.TransferId)
        {
            return;
        }

        await AbortActiveInboundTransferAsync().ConfigureAwait(false);
        UpdateActivity($"Clipboard transfer cancelled: {cancel.Reason}");
    }

    private async Task AbortActiveInboundTransferAsync()
    {
        var transfer = _activeInboundTransfer;
        if (transfer is null)
        {
            return;
        }

        _activeInboundTransfer = null;
        await transfer.CloseActiveStreamAsync().ConfigureAwait(false);
        _stagingStore.DeleteTransferDirectory(transfer.TransferDirectory);
    }

    private ScanResult ScanSourcePaths(IReadOnlyList<string> filePaths, CancellationToken cancellationToken)
    {
        var entries = new List<ScannedEntry>();
        var seenRelativePaths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        long totalBytes = 0;

        foreach (var rawPath in filePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath);
            }
            catch (Exception)
            {
                continue;
            }

            if (File.Exists(fullPath))
            {
                var fileInfo = new FileInfo(fullPath);
                if (IsReparsePoint(fileInfo))
                {
                    continue;
                }

                string relativePath;
                try
                {
                    relativePath = ClipboardPathSanitizer.NormalizeAndValidateRelativePath(fileInfo.Name);
                }
                catch (InvalidDataException)
                {
                    continue;
                }

                if (!seenRelativePaths.Add(relativePath))
                {
                    continue;
                }

                var size = SafeGetFileLength(fileInfo);
                if (size < 0)
                {
                    continue;
                }

                totalBytes += size;
                if (totalBytes > _options.MaxFileTotalBytes)
                {
                    return new ScanResult([], totalBytes, IsOversize: true);
                }

                entries.Add(new ScannedEntry(
                    new ClipboardFileEntryDescriptor(relativePath, size, IsDirectory: false),
                    fileInfo.FullName));
            }
            else if (Directory.Exists(fullPath))
            {
                var rootDir = new DirectoryInfo(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (IsReparsePoint(rootDir) || string.IsNullOrWhiteSpace(rootDir.Name))
                {
                    continue;
                }

                string rootRelativeName;
                try
                {
                    rootRelativeName = ClipboardPathSanitizer.NormalizeAndValidateRelativePath(rootDir.Name);
                }
                catch (InvalidDataException)
                {
                    continue;
                }

                if (!seenRelativePaths.Add(rootRelativeName))
                {
                    continue;
                }

                entries.Add(new ScannedEntry(
                    new ClipboardFileEntryDescriptor(rootRelativeName, 0, IsDirectory: true),
                    rootDir.FullName));

                var stack = new Stack<(DirectoryInfo Dir, string RelativePrefix)>();
                stack.Push((rootDir, rootRelativeName));

                while (stack.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var (currentDir, prefix) = stack.Pop();
                    IEnumerable<FileSystemInfo> children;
                    try
                    {
                        children = currentDir.EnumerateFileSystemInfos();
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    foreach (var child in children)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (IsReparsePoint(child))
                        {
                            continue;
                        }

                        var candidateRelative = $"{prefix}/{child.Name}";
                        string normalizedRelative;
                        try
                        {
                            normalizedRelative = ClipboardPathSanitizer.NormalizeAndValidateRelativePath(candidateRelative);
                        }
                        catch (InvalidDataException)
                        {
                            continue;
                        }

                        if (!seenRelativePaths.Add(normalizedRelative))
                        {
                            continue;
                        }

                        if (child is DirectoryInfo subDir)
                        {
                            entries.Add(new ScannedEntry(
                                new ClipboardFileEntryDescriptor(normalizedRelative, 0, IsDirectory: true),
                                subDir.FullName));
                            stack.Push((subDir, normalizedRelative));
                        }
                        else if (child is FileInfo subFile)
                        {
                            var size = SafeGetFileLength(subFile);
                            if (size < 0)
                            {
                                continue;
                            }

                            totalBytes += size;
                            if (totalBytes > _options.MaxFileTotalBytes)
                            {
                                return new ScanResult([], totalBytes, IsOversize: true);
                            }

                            entries.Add(new ScannedEntry(
                                new ClipboardFileEntryDescriptor(normalizedRelative, size, IsDirectory: false),
                                subFile.FullName));
                        }
                    }
                }
            }
        }

        entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.Descriptor.RelativePath, b.Descriptor.RelativePath));
        return new ScanResult(entries, totalBytes, IsOversize: false);
    }

    private static async Task<OverallHashResult> ComputeOverallSha256Async(
        IReadOnlyList<ScannedEntry> entries,
        int chunkSizeBytes,
        long maxFileTotalBytes,
        CancellationToken cancellationToken)
    {
        var sorted = entries
            .OrderBy(e => e.Descriptor.RelativePath, StringComparer.Ordinal)
            .ToArray();

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(chunkSizeBytes);
        var intBuffer = new byte[sizeof(int)];
        var longBuffer = new byte[sizeof(long)];
        var boolBuffer = new byte[1];
        long totalBytesRead = 0;

        try
        {
            foreach (var entry in sorted)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var pathBytes = Encoding.UTF8.GetBytes(entry.Descriptor.RelativePath);
                BinaryPrimitives.WriteInt32LittleEndian(intBuffer, pathBytes.Length);
                hasher.AppendData(intBuffer);
                hasher.AppendData(pathBytes);

                boolBuffer[0] = entry.Descriptor.IsDirectory ? (byte)1 : (byte)0;
                hasher.AppendData(boolBuffer);

                BinaryPrimitives.WriteInt64LittleEndian(longBuffer, entry.Descriptor.SizeBytes);
                hasher.AppendData(longBuffer);

                if (entry.Descriptor.IsDirectory || entry.Descriptor.SizeBytes == 0)
                {
                    continue;
                }

                await using var stream = new FileStream(
                    entry.FullPath,
                    new FileStreamOptions
                    {
                        Mode = FileMode.Open,
                        Access = FileAccess.Read,
                        Share = FileShare.Read,
                        Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                        BufferSize = Math.Min(chunkSizeBytes, 64 * 1024),
                    });

                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(0, chunkSizeBytes), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    totalBytesRead += read;
                    if (totalBytesRead > maxFileTotalBytes)
                    {
                        return new OverallHashResult(string.Empty, totalBytesRead, IsOversize: true);
                    }

                    hasher.AppendData(buffer, 0, read);
                }
            }

            var hashBytes = hasher.GetHashAndReset();
            return new OverallHashResult(Convert.ToHexStringLower(hashBytes), totalBytesRead, IsOversize: false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task TrySendCancelAsync(Guid transferId, string reason, CancellationToken cancellationToken)
    {
        if (!_session.IsConnected || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await _session
                .SendAsync(new ClipboardTransferCancelMessage(transferId, reason), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private bool IsSuppressedByLoopPreventionFast(ClipboardPayload payload)
    {
        if (payload.Kind is ClipboardContentKind.Text or ClipboardContentKind.PngImage)
        {
            return !string.IsNullOrWhiteSpace(payload.Sha256Hex) &&
                   MatchesLastAppliedRemoteSha256(payload.Sha256Hex);
        }

        if (payload.Kind == ClipboardContentKind.FileDropList)
        {
            if (!string.IsNullOrWhiteSpace(payload.Sha256Hex) &&
                MatchesLastAppliedRemoteSha256(payload.Sha256Hex))
            {
                return true;
            }

            if (payload.FilePaths is { Count: > 0 } &&
                AreAllPathsInsideLastAppliedStagedDirectory(payload.FilePaths))
            {
                return true;
            }
        }

        return false;
    }

    private bool MatchesLastAppliedRemoteSha256(string sha256Hex)
    {
        lock (_stateLock)
        {
            return _lastAppliedRemoteSha256 is not null &&
                   string.Equals(_lastAppliedRemoteSha256, sha256Hex, StringComparison.OrdinalIgnoreCase);
        }
    }

    private bool AreAllPathsInsideLastAppliedStagedDirectory(IReadOnlyList<string> filePaths)
    {
        string? stagedDir;
        lock (_stateLock)
        {
            stagedDir = _lastAppliedStagedDirectory;
        }

        if (string.IsNullOrWhiteSpace(stagedDir))
        {
            return false;
        }

        var fullStagedDir = Path.GetFullPath(stagedDir);
        var stagedPrefix = fullStagedDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullStagedDir
            : fullStagedDir + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var rawPath in filePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return false;
            }

            string fullCandidate;
            try
            {
                fullCandidate = Path.GetFullPath(rawPath);
            }
            catch (Exception)
            {
                return false;
            }

            var isEqualOrChild =
                string.Equals(fullCandidate, fullStagedDir, comparison) ||
                fullCandidate.StartsWith(stagedPrefix, comparison);

            if (!isEqualOrChild)
            {
                return false;
            }
        }

        return true;
    }

    private (string? PreviousSha, string? PreviousDir) SetLastAppliedRemote(string? sha256Hex, string? stagedDirectory)
    {
        lock (_stateLock)
        {
            var previous = (_lastAppliedRemoteSha256, _lastAppliedStagedDirectory);
            _lastAppliedRemoteSha256 = sha256Hex;
            _lastAppliedStagedDirectory = stagedDirectory;
            return previous;
        }
    }

    private void ClearLastAppliedRemote()
    {
        lock (_stateLock)
        {
            _lastAppliedRemoteSha256 = null;
            _lastAppliedStagedDirectory = null;
        }
    }

    private void CancelCurrentOutboundItem()
    {
        lock (_outboundLock)
        {
            try
            {
                _currentOutboundItemCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void SafeStopClipboardProvider()
    {
        try
        {
            _clipboardProvider.Stop();
        }
        catch (Exception)
        {
        }
    }

    private void UpdateActivity(string summary)
    {
        lock (_stateLock)
        {
            _lastActivitySummary = summary;
        }

        ActivityChanged?.Invoke(summary);
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }

    private static bool IsReparsePoint(FileSystemInfo info)
    {
        try
        {
            return (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                   info.LinkTarget is not null;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static long SafeGetFileLength(FileInfo info)
    {
        try
        {
            return info.Length;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private readonly record struct ScannedEntry(
        ClipboardFileEntryDescriptor Descriptor,
        string FullPath);

    private readonly record struct ScanResult(
        IReadOnlyList<ScannedEntry> Entries,
        long TotalBytes,
        bool IsOversize);

    private readonly record struct OverallHashResult(
        string Sha256Hex,
        long TotalBytes,
        bool IsOversize);

    private sealed class InboundEntryState(ClipboardFileEntryDescriptor descriptor, string stagedPath)
    {
        public ClipboardFileEntryDescriptor Descriptor { get; } = descriptor;

        public string StagedPath { get; } = stagedPath;

        public long ReceivedBytes { get; set; }
    }

    private sealed class InboundTransferState(
        Guid transferId,
        string transferDirectory,
        string expectedOverallSha256Hex,
        long expectedTotalBytes,
        InboundEntryState[] entries)
    {
        private FileStream? _activeStream;
        private int _activeStreamEntryIndex = -1;

        public Guid TransferId { get; } = transferId;

        public string TransferDirectory { get; } = transferDirectory;

        public string ExpectedOverallSha256Hex { get; } = expectedOverallSha256Hex;

        public long ExpectedTotalBytes { get; } = expectedTotalBytes;

        public InboundEntryState[] Entries { get; } = entries;

        public long TotalReceivedBytes { get; set; }

        public async Task<FileStream> GetOrOpenWriteStreamAsync(int entryIndex)
        {
            if (_activeStream is not null && _activeStreamEntryIndex == entryIndex)
            {
                return _activeStream;
            }

            await CloseActiveStreamAsync().ConfigureAwait(false);

            var entry = Entries[entryIndex];
            var mode = entry.ReceivedBytes == 0 ? FileMode.Create : FileMode.Open;
            var stream = new FileStream(
                entry.StagedPath,
                new FileStreamOptions
                {
                    Mode = mode,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                });

            if (entry.ReceivedBytes > 0)
            {
                stream.Seek(entry.ReceivedBytes, SeekOrigin.Begin);
            }

            _activeStream = stream;
            _activeStreamEntryIndex = entryIndex;
            return stream;
        }

        public async Task CloseActiveStreamAsync()
        {
            var stream = _activeStream;
            _activeStream = null;
            _activeStreamEntryIndex = -1;

            if (stream is not null)
            {
                try
                {
                    await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }

                try
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
        }
    }
}
