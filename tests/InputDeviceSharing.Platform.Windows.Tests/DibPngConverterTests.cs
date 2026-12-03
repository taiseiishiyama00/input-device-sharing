using System.Buffers.Binary;
using System.IO;
using InputDeviceSharing.Platform.Windows.Clipboard;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class DibPngConverterTests
{
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public void Dib32BitBgra_BottomUp_RoundTripsThroughPngPreservingDimensionsAndColors()
    {
        // 2x2 画像（論理座標 top-down: (0,0)=赤半透明, (1,0)=緑不透明, (0,1)=青不透明, (1,1)=白不透明）
        (byte B, byte G, byte R, byte A)[,] expected =
        {
            { (0, 0, 255, 180), (0, 255, 0, 255) },
            { (255, 0, 0, 255), (240, 245, 250, 255) },
        };

        byte[] sourceDib = Build32BitDib(expected, topDown: false);

        byte[] png = DibPngConverter.DibToPng(sourceDib);
        Assert.True(png.Length > PngMagic.Length);
        Assert.Equal(PngMagic, png[..8]);

        byte[] roundTrippedDib = DibPngConverter.PngToDib(png);
        AssertStandard32BitBottomUpHeader(roundTrippedDib, width: 2, height: 2);
        AssertBottomUpDibPixelsEqual(roundTrippedDib, expected);
    }

    [Fact]
    public void Dib32BitBgra_TopDown_RoundTripsThroughPngWithCorrectRowOrientation()
    {
        (byte B, byte G, byte R, byte A)[,] expected =
        {
            { (10, 20, 30, 255), (40, 50, 60, 255), (70, 80, 90, 200) },
            { (100, 110, 120, 255), (130, 140, 150, 128), (160, 170, 180, 255) },
        };

        byte[] sourceDib = Build32BitDib(expected, topDown: true);
        Assert.Equal(-2, BinaryPrimitives.ReadInt32LittleEndian(sourceDib.AsSpan(8, 4)));

        byte[] png = DibPngConverter.DibToPng(sourceDib);
        byte[] roundTrippedDib = DibPngConverter.PngToDib(png);

        AssertStandard32BitBottomUpHeader(roundTrippedDib, width: 3, height: 2);
        AssertBottomUpDibPixelsEqual(roundTrippedDib, expected);
    }

    [Fact]
    public void Dib32BitBgrx_AllZeroAlphaFromGdi_PreservesVisibleOpaqueColors()
    {
        // GDI / PrintScreen の 32bpp DIB は全ピクセル Alpha=0 で格納される
        (byte B, byte G, byte R, byte A)[,] gdiSource =
        {
            { (15, 120, 230, 0), (200, 50, 10, 0) },
            { (30, 240, 80, 0), (255, 255, 255, 0) },
        };

        (byte B, byte G, byte R, byte A)[,] expectedOpaque =
        {
            { (15, 120, 230, 255), (200, 50, 10, 255) },
            { (30, 240, 80, 255), (255, 255, 255, 255) },
        };

        byte[] dib = Build32BitDib(gdiSource, topDown: false);
        byte[] png = DibPngConverter.DibToPng(dib);
        byte[] roundTrippedDib = DibPngConverter.PngToDib(png);

        AssertStandard32BitBottomUpHeader(roundTrippedDib, width: 2, height: 2);
        AssertBottomUpDibPixelsEqual(roundTrippedDib, expectedOpaque);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dib24BitBgr_OddWidthWithRowPadding_ConvertsToPngAndRoundTrips(bool topDown)
    {
        // 幅 3 (3 * 3 = 9B -> 4B 境界パディングで stride = 12B)
        (byte B, byte G, byte R)[,] bgrPixels =
        {
            { (10, 20, 240), (30, 210, 40), (250, 60, 70) },
            { (80, 90, 100), (110, 120, 130), (140, 150, 160) },
        };

        byte[] dib24 = Build24BitDib(bgrPixels, topDown);
        byte[] png = DibPngConverter.DibToPng(dib24);
        Assert.Equal(PngMagic, png[..8]);

        byte[] roundTrippedDib32 = DibPngConverter.PngToDib(png);
        AssertStandard32BitBottomUpHeader(roundTrippedDib32, width: 3, height: 2);

        (byte B, byte G, byte R, byte A)[,] expected = new (byte, byte, byte, byte)[2, 3];
        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 3; x++)
            {
                var p = bgrPixels[y, x];
                expected[y, x] = (p.B, p.G, p.R, 255);
            }
        }

        AssertBottomUpDibPixelsEqual(roundTrippedDib32, expected);
    }

    [Fact]
    public void Dib32Bit_BiBitfields40ByteHeaderWithMasks_ConvertsAccurately()
    {
        // BITMAPINFOHEADER (40B) + BI_BITFIELDS (3) + 12B masks (RGBA 順のカスタムマスク)
        const int width = 2;
        const int height = 1;
        byte[] dib = new byte[40 + 12 + (width * height * 4)];

        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(0, 4), 40u);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14, 2), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16, 4), 3u); // BI_BITFIELDS

        // RGBA マスク: R=0x000000FF, G=0x0000FF00, B=0x00FF0000
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(40, 4), 0x000000FFu);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(44, 4), 0x0000FF00u);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(48, 4), 0x00FF0000u);

        // ピクセル (0,0): R=220, G=110, B=55
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(52, 4), (55u << 16) | (110u << 8) | 220u);
        // ピクセル (1,0): R=10, G=200, B=240
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(56, 4), (240u << 16) | (200u << 8) | 10u);

        byte[] png = DibPngConverter.DibToPng(dib);
        byte[] roundTripped = DibPngConverter.PngToDib(png);

        AssertStandard32BitBottomUpHeader(roundTripped, width, height);
        AssertBottomUpDibPixelsEqual(roundTripped, new (byte B, byte G, byte R, byte A)[,]
        {
            { (55, 110, 220, 255), (240, 200, 10, 255) },
        });
    }

    [Fact]
    public void Dib32Bit_BitmapV5Header124ByteWithBiBitfields_ConvertsAccurately()
    {
        // Windows 11 の Chrome / Edge / Snipping Tool などが生成する BITMAPV5HEADER (124B) + BI_BITFIELDS
        const int headerSize = 124;
        const int width = 2;
        const int height = 1;
        byte[] dib = new byte[headerSize + (width * height * 4)];

        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(0, 4), headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14, 2), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16, 4), 3u); // BI_BITFIELDS
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(20, 4), (uint)(width * height * 4));

        // V4/V5 ヘッダ内埋め込みカラーマスク (offset 40..55): 標準 BGRA
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(40, 4), 0x00FF0000u); // Red
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(44, 4), 0x0000FF00u); // Green
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(48, 4), 0x000000FFu); // Blue
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(52, 4), 0xFF000000u); // Alpha

        // ピクセルデータは 124B 直後から開始（追加の 12B マスクは付かない）
        dib[124] = 20; dib[125] = 40; dib[126] = 200; dib[127] = 255;
        dib[128] = 180; dib[129] = 90; dib[130] = 30; dib[131] = 160;

        byte[] png = DibPngConverter.DibToPng(dib);
        byte[] roundTripped = DibPngConverter.PngToDib(png);

        AssertStandard32BitBottomUpHeader(roundTripped, width, height);
        AssertBottomUpDibPixelsEqual(roundTripped, new (byte B, byte G, byte R, byte A)[,]
        {
            { (20, 40, 200, 255), (180, 90, 30, 160) },
        });
    }

    [Fact]
    public void DibToPng_InvalidOrTruncatedInput_ThrowsInvalidDataException()
    {
        // 空 / ヘッダ不足
        Assert.Throws<InvalidDataException>(() => DibPngConverter.DibToPng([]));
        Assert.Throws<InvalidDataException>(() => DibPngConverter.DibToPng(new byte[39]));

        // 正常 DIB をベースに各種異常を注入
        byte[] valid = Build32BitDib(new (byte, byte, byte, byte)[,] { { (1, 2, 3, 255) } }, topDown: false);

        // ピクセル途中切断
        Assert.Throws<InvalidDataException>(() => DibPngConverter.DibToPng(valid.AsSpan(0, valid.Length - 1)));

        // biWidth <= 0
        byte[] zeroWidth = valid.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(zeroWidth.AsSpan(4, 4), 0);
        Assert.Throws<InvalidDataException>(() => DibPngConverter.DibToPng(zeroWidth));

        // biHeight == 0
        byte[] zeroHeight = valid.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(zeroHeight.AsSpan(8, 4), 0);
        Assert.Throws<InvalidDataException>(() => DibPngConverter.DibToPng(zeroHeight));

        // biHeight == int.MinValue
        byte[] minHeight = valid.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(minHeight.AsSpan(8, 4), int.MinValue);
        Assert.Throws<InvalidDataException>(() => DibPngConverter.DibToPng(minHeight));

        // 未対応ビット深度 (8bpp)
        byte[] bpp8 = valid.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(bpp8.AsSpan(14, 2), 8);
        Assert.Throws<InvalidDataException>(() => DibPngConverter.DibToPng(bpp8));

        // 未対応圧縮 (BI_RLE8 = 1)
        byte[] rle = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(rle.AsSpan(16, 4), 1u);
        Assert.Throws<InvalidDataException>(() => DibPngConverter.DibToPng(rle));
    }

    [Fact]
    public void PngToDib_InvalidOrTruncatedInput_ThrowsInvalidDataException()
    {
        Assert.Throws<InvalidDataException>(() => DibPngConverter.PngToDib([]));
        Assert.Throws<InvalidDataException>(() => DibPngConverter.PngToDib("not a png"u8));

        // シグネチャだけで中身が欠損した PNG
        Assert.Throws<InvalidDataException>(() => DibPngConverter.PngToDib(PngMagic));
    }

    private static byte[] Build32BitDib((byte B, byte G, byte R, byte A)[,] topDownPixels, bool topDown)
    {
        int height = topDownPixels.GetLength(0);
        int width = topDownPixels.GetLength(1);
        int stride = width * 4;
        int pixelBytes = stride * height;
        byte[] dib = new byte[40 + pixelBytes];

        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(0, 4), 40u);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), topDown ? -height : height);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14, 2), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(20, 4), (uint)pixelBytes);

        for (int y = 0; y < height; y++)
        {
            int dstRow = topDown ? y : (height - 1 - y);
            for (int x = 0; x < width; x++)
            {
                var p = topDownPixels[y, x];
                int offset = 40 + (dstRow * stride) + (x * 4);
                dib[offset] = p.B;
                dib[offset + 1] = p.G;
                dib[offset + 2] = p.R;
                dib[offset + 3] = p.A;
            }
        }

        return dib;
    }

    private static byte[] Build24BitDib((byte B, byte G, byte R)[,] topDownPixels, bool topDown)
    {
        int height = topDownPixels.GetLength(0);
        int width = topDownPixels.GetLength(1);
        int stride = ((width * 3) + 3) & ~3;
        int pixelBytes = stride * height;
        byte[] dib = new byte[40 + pixelBytes];

        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(0, 4), 40u);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), topDown ? -height : height);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14, 2), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(20, 4), (uint)pixelBytes);

        for (int y = 0; y < height; y++)
        {
            int dstRow = topDown ? y : (height - 1 - y);
            for (int x = 0; x < width; x++)
            {
                var p = topDownPixels[y, x];
                int offset = 40 + (dstRow * stride) + (x * 3);
                dib[offset] = p.B;
                dib[offset + 1] = p.G;
                dib[offset + 2] = p.R;
            }
        }

        return dib;
    }

    private static void AssertStandard32BitBottomUpHeader(byte[] dib, int width, int height)
    {
        Assert.Equal(40 + (width * height * 4), dib.Length);
        Assert.Equal(40u, BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(0, 4)));
        Assert.Equal(width, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4, 4)));
        Assert.Equal(height, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8, 4)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(12, 2)));
        Assert.Equal((ushort)32, BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14, 2)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16, 4)));
    }

    private static void AssertBottomUpDibPixelsEqual(byte[] dib, (byte B, byte G, byte R, byte A)[,] expectedTopDown)
    {
        int height = expectedTopDown.GetLength(0);
        int width = expectedTopDown.GetLength(1);
        int stride = width * 4;

        for (int y = 0; y < height; y++)
        {
            int dibRow = height - 1 - y;
            for (int x = 0; x < width; x++)
            {
                int offset = 40 + (dibRow * stride) + (x * 4);
                var actual = (dib[offset], dib[offset + 1], dib[offset + 2], dib[offset + 3]);
                Assert.Equal(expectedTopDown[y, x], actual);
            }
        }
    }
}
