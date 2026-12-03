using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InputDeviceSharing.Platform.Windows.Native;

namespace InputDeviceSharing.Platform.Windows.Clipboard;

/// <summary>
/// Windows クリップボードの <c>CF_DIB</c>（<c>BITMAPINFOHEADER</c> / V4 / V5）と PNG バイト列を相互変換する。
/// 24-bit BGR および 32-bit BGRA、ボトムアップ（<c>biHeight &gt; 0</c>）とトップダウン（<c>biHeight &lt; 0</c>）、
/// <c>BI_RGB</c> と <c>BI_BITFIELDS</c> に対応する。
/// </summary>
public static class DibPngConverter
{
    public const int BitmapInfoHeaderSize = 40;
    private const int MaxImageDimension = 32_768;
    private const long MaxRawPixelBytes = 256L * 1024 * 1024;
    private const double DefaultDpi = 96.0;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static byte[] DibToPng(ReadOnlySpan<byte> dibBytes)
    {
        if (dibBytes.Length < BitmapInfoHeaderSize)
        {
            throw new InvalidDataException(
                $"DIB ヘッダが短すぎます。必要={BitmapInfoHeaderSize}B 以上, 実際={dibBytes.Length}B");
        }

        uint biSize = BinaryPrimitives.ReadUInt32LittleEndian(dibBytes.Slice(0, 4));
        int biWidth = BinaryPrimitives.ReadInt32LittleEndian(dibBytes.Slice(4, 4));
        int biHeight = BinaryPrimitives.ReadInt32LittleEndian(dibBytes.Slice(8, 4));
        ushort biPlanes = BinaryPrimitives.ReadUInt16LittleEndian(dibBytes.Slice(12, 2));
        ushort biBitCount = BinaryPrimitives.ReadUInt16LittleEndian(dibBytes.Slice(14, 2));
        uint biCompression = BinaryPrimitives.ReadUInt32LittleEndian(dibBytes.Slice(16, 4));
        uint biClrUsed = BinaryPrimitives.ReadUInt32LittleEndian(dibBytes.Slice(32, 4));

        if (biSize < BitmapInfoHeaderSize || biSize > (uint)dibBytes.Length)
        {
            throw new InvalidDataException($"DIB ヘッダサイズ biSize が不正です: {biSize}");
        }

        if (biWidth <= 0 || biWidth > MaxImageDimension)
        {
            throw new InvalidDataException($"DIB 幅 biWidth が不正です: {biWidth}");
        }

        if (biHeight == 0 || biHeight == int.MinValue)
        {
            throw new InvalidDataException($"DIB 高さ biHeight が不正です: {biHeight}");
        }

        bool isTopDown = biHeight < 0;
        int height = Math.Abs(biHeight);
        if (height > MaxImageDimension)
        {
            throw new InvalidDataException($"DIB 高さが上限を超えています: {height}");
        }

        if (biPlanes != 1)
        {
            throw new InvalidDataException($"DIB プレーン数 biPlanes が不正です: {biPlanes}");
        }

        if (biBitCount is not (24 or 32))
        {
            throw new InvalidDataException($"未対応の DIB ビット深度です: {biBitCount}bpp");
        }

        if (biCompression is not (NativeMethods.BiRgb or ClipboardNativeMethods.BiBitfields))
        {
            throw new InvalidDataException($"未対応の DIB 圧縮形式です: {biCompression}");
        }

        if (biCompression == ClipboardNativeMethods.BiBitfields && biBitCount != 32)
        {
            throw new InvalidDataException($"BI_BITFIELDS は 32bpp のみ対応しています（指定={biBitCount}bpp）。");
        }

        // BITMAPINFOHEADER (40B) + BI_BITFIELDS の場合はヘッダ直後に 12B のカラーマスクが続く。
        // V4 (108B) / V5 (124B) ではカラーマスクがヘッダ内 (offset 40..55) に埋め込まれている。
        long extraMaskBytes = (biCompression == ClipboardNativeMethods.BiBitfields && biSize == BitmapInfoHeaderSize) ? 12L : 0L;
        long colorTableBytes = (long)biClrUsed * 4L;
        long pixelOffsetLong = biSize + extraMaskBytes + colorTableBytes;

        if (pixelOffsetLong < BitmapInfoHeaderSize || pixelOffsetLong > dibBytes.Length)
        {
            throw new InvalidDataException(
                $"DIB ピクセルデータの開始位置がバッファ長を超えています。offset={pixelOffsetLong}, length={dibBytes.Length}");
        }

        long srcStrideLong = (((long)biWidth * biBitCount) + 31L) / 32L * 4L;
        long requiredPixelBytes = srcStrideLong * height;
        if (requiredPixelBytes <= 0 || requiredPixelBytes > MaxRawPixelBytes)
        {
            throw new InvalidDataException($"DIB ピクセルデータサイズが上限外です: {requiredPixelBytes}B");
        }

        if (pixelOffsetLong + requiredPixelBytes > dibBytes.Length)
        {
            throw new InvalidDataException(
                $"DIB ピクセルデータが途中で切れています。必要={pixelOffsetLong + requiredPixelBytes}B, 実際={dibBytes.Length}B");
        }

        int pixelOffset = (int)pixelOffsetLong;
        int srcStride = (int)srcStrideLong;
        ReadOnlySpan<byte> pixelData = dibBytes.Slice(pixelOffset, (int)requiredPixelBytes);

        BitmapSource bitmap = biBitCount == 24
            ? Create24BitBitmapSource(biWidth, height, isTopDown, srcStride, pixelData)
            : Create32BitBitmapSource(dibBytes, biSize, biWidth, height, isTopDown, biCompression, srcStride, pixelData);

        bitmap.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    public static byte[] PngToDib(ReadOnlySpan<byte> pngBytes)
    {
        if (pngBytes.Length < PngSignature.Length || !pngBytes[..PngSignature.Length].SequenceEqual(PngSignature))
        {
            throw new InvalidDataException("有効な PNG シグネチャではありません。");
        }

        BitmapSource source;
        try
        {
            using var ms = new MemoryStream(pngBytes.ToArray(), writable: false);
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
            {
                throw new InvalidDataException("PNG に画像フレームが含まれていません。");
            }

            source = decoder.Frames[0];
            if (source.Format != PixelFormats.Bgra32)
            {
                var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, destinationPalette: null, alphaThreshold: 0);
                converted.Freeze();
                source = converted;
            }
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is FileFormatException or NotSupportedException or COMException or ArgumentException)
        {
            throw new InvalidDataException("PNG データのデコードに失敗しました。", ex);
        }

        int width = source.PixelWidth;
        int height = source.PixelHeight;
        if (width <= 0 || height <= 0 || width > MaxImageDimension || height > MaxImageDimension)
        {
            throw new InvalidDataException($"PNG の画像サイズが不正です: {width}x{height}");
        }

        int stride = checked(width * 4);
        long pixelBytesLong = (long)stride * height;
        if (pixelBytesLong > MaxRawPixelBytes)
        {
            throw new InvalidDataException($"展開後の DIB サイズが上限を超えています: {pixelBytesLong}B");
        }

        int pixelBytes = (int)pixelBytesLong;
        byte[] topDownPixels = new byte[pixelBytes];
        source.CopyPixels(topDownPixels, stride, 0);

        byte[] dib = new byte[checked(BitmapInfoHeaderSize + pixelBytes)];
        Span<byte> header = dib.AsSpan(0, BitmapInfoHeaderSize);

        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(0, 4), BitmapInfoHeaderSize); // biSize
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), width);                 // biWidth
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(8, 4), height);                // biHeight (>0: bottom-up)
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(12, 2), 1);                   // biPlanes
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(14, 2), 32);                  // biBitCount (BGRA)
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), NativeMethods.BiRgb); // biCompression = BI_RGB
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(20, 4), (uint)pixelBytes);    // biSizeImage
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24, 4), 0);                    // biXPelsPerMeter
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28, 4), 0);                    // biYPelsPerMeter
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(32, 4), 0u);                  // biClrUsed
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(36, 4), 0u);                  // biClrImportant

        // ボトムアップ DIB として行を反転配置
        for (int y = 0; y < height; y++)
        {
            int dstRow = height - 1 - y;
            topDownPixels.AsSpan(y * stride, stride)
                .CopyTo(dib.AsSpan(BitmapInfoHeaderSize + (dstRow * stride), stride));
        }

        return dib;
    }

    private static BitmapSource Create24BitBitmapSource(
        int width,
        int height,
        bool isTopDown,
        int stride,
        ReadOnlySpan<byte> pixelData)
    {
        byte[] topDownPixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            int srcRow = isTopDown ? y : (height - 1 - y);
            pixelData.Slice(srcRow * stride, stride).CopyTo(topDownPixels.AsSpan(y * stride, stride));
        }

        return BitmapSource.Create(width, height, DefaultDpi, DefaultDpi, PixelFormats.Bgr24, palette: null, topDownPixels, stride);
    }

    private static BitmapSource Create32BitBitmapSource(
        ReadOnlySpan<byte> dibBytes,
        uint biSize,
        int width,
        int height,
        bool isTopDown,
        uint biCompression,
        int stride,
        ReadOnlySpan<byte> pixelData)
    {
        bool useCustomMasks = false;
        uint redMask = 0x00FF0000u;
        uint greenMask = 0x0000FF00u;
        uint blueMask = 0x000000FFu;
        uint alphaMask = 0xFF000000u;
        bool explicitNoAlpha = false;

        if (biCompression == ClipboardNativeMethods.BiBitfields)
        {
            if (dibBytes.Length < 52)
            {
                throw new InvalidDataException("BI_BITFIELDS のカラーマスクが不足しています。");
            }

            redMask = BinaryPrimitives.ReadUInt32LittleEndian(dibBytes.Slice(40, 4));
            greenMask = BinaryPrimitives.ReadUInt32LittleEndian(dibBytes.Slice(44, 4));
            blueMask = BinaryPrimitives.ReadUInt32LittleEndian(dibBytes.Slice(48, 4));
            alphaMask = biSize >= 56 ? BinaryPrimitives.ReadUInt32LittleEndian(dibBytes.Slice(52, 4)) : 0u;

            if (redMask == 0 || greenMask == 0 || blueMask == 0)
            {
                throw new InvalidDataException("BI_BITFIELDS の RGB カラーマスクに 0 が指定されています。");
            }

            explicitNoAlpha = biSize >= 56 && alphaMask == 0;
            bool isStandardBgrLayout = redMask == 0x00FF0000u
                                    && greenMask == 0x0000FF00u
                                    && blueMask == 0x000000FFu
                                    && (alphaMask == 0u || alphaMask == 0xFF000000u);
            useCustomMasks = !isStandardBgrLayout;
        }

        byte[] topDownPixels = new byte[stride * height];
        bool hasNonZeroAlpha = false;
        bool hasNonZeroRgb = false;

        if (!useCustomMasks)
        {
            for (int y = 0; y < height; y++)
            {
                int srcRow = isTopDown ? y : (height - 1 - y);
                ReadOnlySpan<byte> srcLine = pixelData.Slice(srcRow * stride, stride);
                Span<byte> dstLine = topDownPixels.AsSpan(y * stride, stride);
                srcLine.CopyTo(dstLine);

                for (int x = 0; x < width; x++)
                {
                    int px = x * 4;
                    if (!hasNonZeroRgb && (dstLine[px] != 0 || dstLine[px + 1] != 0 || dstLine[px + 2] != 0))
                    {
                        hasNonZeroRgb = true;
                    }

                    if (!hasNonZeroAlpha && dstLine[px + 3] != 0)
                    {
                        hasNonZeroAlpha = true;
                    }
                }
            }
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                int srcRow = isTopDown ? y : (height - 1 - y);
                ReadOnlySpan<byte> srcLine = pixelData.Slice(srcRow * stride, stride);
                Span<byte> dstLine = topDownPixels.AsSpan(y * stride, stride);

                for (int x = 0; x < width; x++)
                {
                    int px = x * 4;
                    uint raw = BinaryPrimitives.ReadUInt32LittleEndian(srcLine.Slice(px, 4));
                    byte b = ExtractChannel(raw, blueMask);
                    byte g = ExtractChannel(raw, greenMask);
                    byte r = ExtractChannel(raw, redMask);
                    byte a = alphaMask != 0 ? ExtractChannel(raw, alphaMask) : (byte)255;

                    dstLine[px] = b;
                    dstLine[px + 1] = g;
                    dstLine[px + 2] = r;
                    dstLine[px + 3] = a;

                    if (!hasNonZeroRgb && (b != 0 || g != 0 || r != 0))
                    {
                        hasNonZeroRgb = true;
                    }

                    if (!hasNonZeroAlpha && a != 0)
                    {
                        hasNonZeroAlpha = true;
                    }
                }
            }
        }

        // GDI / PrintScreen 由来の 32bpp BGRX（全ピクセル Alpha=0 かつ RGB!=0）は不透明 Bgr32 として扱う
        PixelFormat pixelFormat = explicitNoAlpha || (!hasNonZeroAlpha && hasNonZeroRgb)
            ? PixelFormats.Bgr32
            : PixelFormats.Bgra32;

        return BitmapSource.Create(width, height, DefaultDpi, DefaultDpi, pixelFormat, palette: null, topDownPixels, stride);
    }

    private static byte ExtractChannel(uint pixel, uint mask)
    {
        int shift = BitOperations.TrailingZeroCount(mask);
        uint maxVal = mask >> shift;
        if (maxVal == 0)
        {
            return 0;
        }

        uint value = (pixel & mask) >> shift;
        return maxVal == 255
            ? (byte)value
            : (byte)((value * 255u + (maxVal / 2u)) / maxVal);
    }
}
