using System.Buffers.Binary;
using System.IO;
using System.Text;
using InputDeviceSharing.Platform.Windows.Clipboard;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class DropFilesCodecTests
{
    [Fact]
    public void EncodeAndDecode_SingleAsciiPath_ProducesExactHeaderAndRoundTrips()
    {
        string[] input = [@"C:\Temp\sample.txt"];

        byte[] encoded = DropFilesCodec.Encode(input);

        // DROPFILES 20B ヘッダ検証: [pFiles=20][pt.x=0][pt.y=0][fNC=0][fWide=1]
        Assert.Equal(20u, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(0, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(4, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(8, 4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(12, 4)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(16, 4)));

        // 末尾の二重 UTF-16LE NUL 終端 (4B ゼロ) を検証
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, encoded[^4..]);

        IReadOnlyList<string> decoded = DropFilesCodec.Decode(encoded);
        Assert.Equal(input, decoded);
    }

    [Fact]
    public void EncodeAndDecode_MultipleFiles_RoundTripsInExactOrder()
    {
        string[] input =
        [
            @"C:\Work\Alpha\file1.cs",
            @"D:\Shared Folder\Sub Dir\image.png",
            @"\\server\share\archive.zip",
        ];

        byte[] encoded = DropFilesCodec.Encode(input);
        IReadOnlyList<string> decoded = DropFilesCodec.Decode(encoded);

        Assert.Equal(input, decoded);
    }

    [Fact]
    public void EncodeAndDecode_JapaneseAndUnicodePaths_RoundTripsAccurately()
    {
        string[] input =
        [
            @"C:\ユーザー\ドキュメント\会議資料 2026\設計書_最終版.docx",
            @"D:\共有フォルダ\テスト画像\スクリーンショット（日本語）.png",
            @"C:\Temp\emoji_🎉_αβγ.txt",
        ];

        byte[] encoded = DropFilesCodec.Encode(input);
        IReadOnlyList<string> decoded = DropFilesCodec.Decode(encoded);

        Assert.Equal(input, decoded);
    }

    [Fact]
    public void Decode_WithTrailingGlobalAllocPaddingBytes_StillDecodesCleanly()
    {
        string[] input = [@"C:\Data\report.pdf", @"C:\Data\資料.xlsx"];
        byte[] encoded = DropFilesCodec.Encode(input);

        // Win32 GlobalSize はヒープ粒度でパディングされることがある
        byte[] padded = new byte[encoded.Length + 12];
        encoded.CopyTo(padded, 0);
        padded[^1] = 0xAA;

        IReadOnlyList<string> decoded = DropFilesCodec.Decode(padded);
        Assert.Equal(input, decoded);
    }

    [Fact]
    public void Decode_AnsiDropFiles_DecodesPathsCleanly()
    {
        byte[] payload = Encoding.Latin1.GetBytes("C:\\a.txt\0C:\\b.txt\0\0");
        byte[] buffer = new byte[DropFilesCodec.HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), DropFilesCodec.HeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16, 4), 0u); // fWide = 0 (ANSI)
        payload.CopyTo(buffer, DropFilesCodec.HeaderSize);

        IReadOnlyList<string> decoded = DropFilesCodec.Decode(buffer);
        Assert.Equal([@"C:\a.txt", @"C:\b.txt"], decoded);
    }

    [Fact]
    public void Encode_InvalidInputs_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentNullException>(() => DropFilesCodec.Encode(null!));
        Assert.Throws<ArgumentException>(() => DropFilesCodec.Encode([]));
        Assert.Throws<ArgumentException>(() => DropFilesCodec.Encode([""]));
        Assert.Throws<ArgumentException>(() => DropFilesCodec.Encode(["   "]));
        Assert.Throws<ArgumentException>(() => DropFilesCodec.Encode(["C:\\bad\0path.txt"]));
    }

    [Fact]
    public void Decode_InvalidOrTruncatedBuffers_ThrowsInvalidDataException()
    {
        // 20B 未満
        Assert.Throws<InvalidDataException>(() => DropFilesCodec.Decode(new byte[19]));

        // pFiles < 20
        byte[] badOffsetLow = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(badOffsetLow.AsSpan(0, 4), 16u);
        BinaryPrimitives.WriteUInt32LittleEndian(badOffsetLow.AsSpan(16, 4), 1u);
        Assert.Throws<InvalidDataException>(() => DropFilesCodec.Decode(badOffsetLow));

        // pFiles >= Length
        byte[] badOffsetHigh = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(badOffsetHigh.AsSpan(0, 4), 24u);
        BinaryPrimitives.WriteUInt32LittleEndian(badOffsetHigh.AsSpan(16, 4), 1u);
        Assert.Throws<InvalidDataException>(() => DropFilesCodec.Decode(badOffsetHigh));

        // 空リスト（終端 NUL のみ）
        byte[] emptyList = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(emptyList.AsSpan(0, 4), 20u);
        BinaryPrimitives.WriteUInt32LittleEndian(emptyList.AsSpan(16, 4), 1u);
        Assert.Throws<InvalidDataException>(() => DropFilesCodec.Decode(emptyList));

        // 末尾二重 NUL の最後の 2B が欠落（単一 NUL のみ）
        byte[] valid = DropFilesCodec.Encode([@"C:\Temp\a.txt"]);
        Assert.Throws<InvalidDataException>(() => DropFilesCodec.Decode(valid.AsSpan(0, valid.Length - 2)));

        // パス文字列の途中で切断（NUL 終端なし）
        Assert.Throws<InvalidDataException>(() => DropFilesCodec.Decode(valid.AsSpan(0, valid.Length - 6)));
    }
}
