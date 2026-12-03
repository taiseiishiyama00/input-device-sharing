namespace InputDeviceSharing.Core.Clipboard;

/// <summary>
/// クリップボード経由のファイル転送で使用する相対パスを検証・正規化し、
/// パストラバーサルや Windows 予約デバイス名による危険な書き込みを防止する。
/// </summary>
public static class ClipboardPathSanitizer
{
    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON",
        "PRN",
        "AUX",
        "NUL",
        "COM1",
        "COM2",
        "COM3",
        "COM4",
        "COM5",
        "COM6",
        "COM7",
        "COM8",
        "COM9",
        "LPT1",
        "LPT2",
        "LPT3",
        "LPT4",
        "LPT5",
        "LPT6",
        "LPT7",
        "LPT8",
        "LPT9",
    };

    /// <summary>
    /// '/' 区切りの相対パスを検証し、正規化済みの相対パスを返す。
    /// 危険なパスや不正なセグメントを含む場合は <see cref="InvalidDataException"/> を送出する。
    /// </summary>
    public static string NormalizeAndValidateRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new InvalidDataException("相対パスが空です。");
        }

        if (relativePath[0] == '/' || relativePath[^1] == '/')
        {
            throw new InvalidDataException($"先頭または末尾に '/' を含む相対パスは許可されません: '{relativePath}'");
        }

        if (Path.IsPathRooted(relativePath) || Path.IsPathFullyQualified(relativePath))
        {
            throw new InvalidDataException($"ルート付きパスは許可されません: '{relativePath}'");
        }

        foreach (var ch in relativePath)
        {
            if (ch == '\\')
            {
                throw new InvalidDataException($"バックスラッシュを含む相対パスは許可されません: '{relativePath}'");
            }

            if (ch == ':')
            {
                throw new InvalidDataException($"ドライブ文字またはストリーム区切り ':' は許可されません: '{relativePath}'");
            }

            if (char.IsControl(ch))
            {
                throw new InvalidDataException($"制御文字を含む相対パスは許可されません: '{relativePath}'");
            }

            if (ch is '<' or '>' or '"' or '|' or '?' or '*')
            {
                throw new InvalidDataException($"ファイル名に使用できない文字 '{ch}' が含まれています: '{relativePath}'");
            }
        }

        var segments = relativePath.Split('/');
        foreach (var segment in segments)
        {
            ValidateSegment(segment, relativePath);
        }

        return relativePath;
    }

    /// <summary>
    /// 相対パスを検証し、<paramref name="transferRootDirectory"/> 配下の安全な絶対パスへ解決する。
    /// 解決結果が <paramref name="transferRootDirectory"/> の配下に厳密に収まらない場合は
    /// <see cref="InvalidDataException"/> を送出する。
    /// </summary>
    public static string ResolveSafeStagingPath(string transferRootDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(transferRootDirectory))
        {
            throw new ArgumentException("ステージング基準ディレクトリが空です。", nameof(transferRootDirectory));
        }

        var normalized = NormalizeAndValidateRelativePath(relativePath);
        var fullRoot = Path.GetFullPath(transferRootDirectory);
        var rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        var combined = Path.Combine(fullRoot, normalized.Replace('/', Path.DirectorySeparatorChar));
        var fullTarget = Path.GetFullPath(combined);

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullTarget.StartsWith(rootWithSeparator, comparison) ||
            fullTarget.Length <= rootWithSeparator.Length)
        {
            throw new InvalidDataException($"解決先パスがステージングディレクトリ外を指しています: '{relativePath}'");
        }

        return fullTarget;
    }

    private static void ValidateSegment(string segment, string fullRelativePath)
    {
        if (segment.Length == 0)
        {
            throw new InvalidDataException($"空のパスセグメントは許可されません: '{fullRelativePath}'");
        }

        if (segment is "." or "..")
        {
            throw new InvalidDataException($"パストラバーサルセグメント '{segment}' は許可されません: '{fullRelativePath}'");
        }

        if (segment[^1] is ' ' or '.')
        {
            throw new InvalidDataException($"末尾が空白またはドットのセグメントは許可されません: '{fullRelativePath}'");
        }

        var dotIndex = segment.IndexOf('.');
        var baseName = (dotIndex >= 0 ? segment[..dotIndex] : segment).TrimEnd(' ');
        if (WindowsReservedDeviceNames.Contains(baseName))
        {
            throw new InvalidDataException($"Windows 予約デバイス名 '{segment}' は許可されません: '{fullRelativePath}'");
        }
    }
}
