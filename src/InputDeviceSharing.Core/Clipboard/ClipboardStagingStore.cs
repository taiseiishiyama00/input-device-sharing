using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Clipboard;

/// <summary>
/// 受信したファイル・フォルダを一時ステージングディレクトリへ配置し、
/// 古い転送ディレクトリの保持数管理と破棄を行うストア。
/// </summary>
public sealed class ClipboardStagingStore
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, long> _creationSequenceByDirName = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private long _nextSequence;

    public static string DefaultRootDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InputDeviceSharing",
            "ClipboardFiles");

    public ClipboardStagingStore(string? rootDirectory = null)
    {
        var resolvedRoot = string.IsNullOrWhiteSpace(rootDirectory)
            ? DefaultRootDirectory
            : rootDirectory;
        RootDirectory = Path.GetFullPath(resolvedRoot);
    }

    public string RootDirectory { get; }

    /// <summary>
    /// 指定された <paramref name="transferId"/> 用のステージングディレクトリを作成する。
    /// </summary>
    public string CreateTransferDirectory(Guid transferId)
    {
        if (transferId == Guid.Empty)
        {
            throw new ArgumentException("TransferId が空です。", nameof(transferId));
        }

        var dirName = transferId.ToString("N");
        var transferDirectory = Path.Combine(RootDirectory, dirName);
        Directory.CreateDirectory(transferDirectory);

        lock (_sync)
        {
            _creationSequenceByDirName[dirName] = ++_nextSequence;
        }

        return transferDirectory;
    }

    /// <summary>
    /// 転送エントリ群からトップレベル要素（先頭パスセグメント）を一意・順序維持で抽出し、
    /// <paramref name="transferDirectory"/> 内の絶対パス一覧を返す。
    /// </summary>
    public IReadOnlyList<string> GetTopLevelStagedPaths(
        string transferDirectory,
        IReadOnlyList<ClipboardFileEntryDescriptor> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transferDirectory);
        ArgumentNullException.ThrowIfNull(entries);

        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var result = new List<string>();

        foreach (var entry in entries)
        {
            var normalized = ClipboardPathSanitizer.NormalizeAndValidateRelativePath(entry.RelativePath);
            var slashIndex = normalized.IndexOf('/');
            var topLevelName = slashIndex >= 0 ? normalized[..slashIndex] : normalized;

            if (seen.Add(topLevelName))
            {
                result.Add(ClipboardPathSanitizer.ResolveSafeStagingPath(transferDirectory, topLevelName));
            }
        }

        return result;
    }

    /// <summary>
    /// 保持上限 <paramref name="maxRetainedTransfers"/> を超える古い転送ディレクトリを削除する（ベストエフォート）。
    /// </summary>
    public void CleanupOldTransfers(int maxRetainedTransfers, Guid? keepTransferId = null)
    {
        if (!Directory.Exists(RootDirectory))
        {
            return;
        }

        var retainLimit = Math.Max(0, maxRetainedTransfers);
        var keepDirName = keepTransferId is { } id && id != Guid.Empty ? id.ToString("N") : null;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        DirectoryInfo[] directories;
        try
        {
            directories = new DirectoryInfo(RootDirectory).GetDirectories();
        }
        catch (Exception)
        {
            return;
        }

        List<(DirectoryInfo Info, long Sequence, bool IsKeep)> ordered;
        lock (_sync)
        {
            ordered = directories
                .Select(d => (
                    Info: d,
                    Sequence: _creationSequenceByDirName.TryGetValue(d.Name, out var seq) ? seq : 0L,
                    IsKeep: keepDirName is not null && string.Equals(d.Name, keepDirName, comparison)))
                .OrderByDescending(x => x.IsKeep)
                .ThenByDescending(x => x.Sequence)
                .ThenByDescending(x => SafeGetLastWriteTimeUtc(x.Info))
                .ThenByDescending(x => SafeGetCreationTimeUtc(x.Info))
                .ToList();
        }

        var retainedCount = 0;
        foreach (var item in ordered)
        {
            if (item.IsKeep)
            {
                retainedCount++;
                continue;
            }

            if (retainedCount < retainLimit)
            {
                retainedCount++;
                continue;
            }

            DeleteTransferDirectory(item.Info.FullName);
            lock (_sync)
            {
                _creationSequenceByDirName.Remove(item.Info.Name);
            }
        }
    }

    /// <summary>
    /// 指定された転送ディレクトリを削除する（ロック済みファイル等があっても例外を送出しない）。
    /// </summary>
    public void DeleteTransferDirectory(string transferDirectory)
    {
        if (string.IsNullOrWhiteSpace(transferDirectory))
        {
            return;
        }

        try
        {
            if (Directory.Exists(transferDirectory))
            {
                Directory.Delete(transferDirectory, recursive: true);
            }
        }
        catch (Exception)
        {
            // ベストエフォート削除: 使用中ファイル等による例外は握りつぶす。
        }
    }

    private static DateTime SafeGetLastWriteTimeUtc(DirectoryInfo info)
    {
        try
        {
            return info.LastWriteTimeUtc;
        }
        catch (Exception)
        {
            return DateTime.MinValue;
        }
    }

    private static DateTime SafeGetCreationTimeUtc(DirectoryInfo info)
    {
        try
        {
            return info.CreationTimeUtc;
        }
        catch (Exception)
        {
            return DateTime.MinValue;
        }
    }
}
