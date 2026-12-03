using InputDeviceSharing.Core.Clipboard;

namespace InputDeviceSharing.Core.Tests;

public sealed class ClipboardPathSanitizerTests
{
    [Theory]
    [InlineData("report.pdf")]
    [InlineData("folder/sub/file.txt")]
    [InlineData("日本語フォルダ/議事録 (2026).docx")]
    [InlineData("深い階層/第2層/画像_01.png")]
    [InlineData(".gitignore")]
    [InlineData("project/.env.local")]
    [InlineData("console.txt")]
    [InlineData("null.log")]
    [InlineData("com10.txt")]
    [InlineData("lpt0.bin")]
    public void NormalizeAndValidateRelativePath_AcceptsValidPaths(string path)
    {
        var normalized = ClipboardPathSanitizer.NormalizeAndValidateRelativePath(path);
        Assert.Equal(path, normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../evil.txt")]
    [InlineData("a/../../b")]
    [InlineData("a/./b.txt")]
    [InlineData("a//b.txt")]
    [InlineData("/a")]
    [InlineData("/a/b.txt")]
    [InlineData("a/b/")]
    [InlineData("\\a")]
    [InlineData("a\\b.txt")]
    [InlineData("C:\\a.txt")]
    [InlineData("C:/a.txt")]
    [InlineData("C:a.txt")]
    [InlineData("file.txt:ads")]
    [InlineData("a/b\0c.txt")]
    [InlineData("a/b\nc.txt")]
    [InlineData("a/b\tc.txt")]
    [InlineData("folder/name ")]
    [InlineData("folder/name.")]
    [InlineData("folder/sub./file.txt")]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("NUL")]
    [InlineData("nul.txt")]
    [InlineData("folder/COM1")]
    [InlineData("folder/com9.tar.gz")]
    [InlineData("folder/LPT1.txt")]
    [InlineData("folder/lpt9")]
    [InlineData("folder/CON .txt")]
    [InlineData("a/bad<name>.txt")]
    [InlineData("a/bad|name.txt")]
    [InlineData("a/bad?name.txt")]
    [InlineData("a/bad*name.txt")]
    public void NormalizeAndValidateRelativePath_RejectsUnsafeOrInvalidPaths(string unsafePath)
    {
        Assert.Throws<InvalidDataException>(() =>
            ClipboardPathSanitizer.NormalizeAndValidateRelativePath(unsafePath));
    }

    [Fact]
    public void NormalizeAndValidateRelativePath_RejectsNull()
    {
        Assert.Throws<InvalidDataException>(() =>
            ClipboardPathSanitizer.NormalizeAndValidateRelativePath(null!));
    }

    [Fact]
    public void ResolveSafeStagingPath_ResolvesInsideTransferRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "ids-sanitizer-test", Guid.NewGuid().ToString("N"));
        var resolved = ClipboardPathSanitizer.ResolveSafeStagingPath(root, "日本語フォルダ/nested/資料.txt");

        var expected = Path.GetFullPath(Path.Combine(root, "日本語フォルダ", "nested", "資料.txt"));
        Assert.Equal(expected, resolved);
        Assert.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("sub/../../escape.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("sub/NUL.txt")]
    public void ResolveSafeStagingPath_RejectsTraversalAndReservedNames(string unsafePath)
    {
        var root = Path.Combine(Path.GetTempPath(), "ids-sanitizer-test", Guid.NewGuid().ToString("N"));
        Assert.Throws<InvalidDataException>(() =>
            ClipboardPathSanitizer.ResolveSafeStagingPath(root, unsafePath));
    }
}
