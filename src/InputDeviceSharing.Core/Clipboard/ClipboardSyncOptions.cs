using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Clipboard;

/// <summary>
/// クリップボード同期のサイズ制限・チャンクサイズ・ステージング保持設定。
/// </summary>
public sealed record ClipboardSyncOptions
{
    public int MaxTextOrImageBytes { get; init; } = ProtocolConstants.DefaultMaxClipboardBytes;

    public long MaxFileTotalBytes { get; init; } = ProtocolConstants.DefaultMaxClipboardFileTotalBytes;

    public int ChunkSizeBytes { get; init; } = ProtocolConstants.DefaultClipboardChunkSize;

    public string StagingRootDirectory { get; init; } = ClipboardStagingStore.DefaultRootDirectory;

    public int MaxRetainedStagingTransfers { get; init; } = 5;
}
