using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace InputDeviceSharing.Platform.Windows.Clipboard;

/// <summary>
/// Win32 <c>CF_HDROP</c> (<c>DROPFILES</c>) バイナリ形式のエンコード・デコードを行う純粋コーデック。
/// ヘッダ 20 バイト ([pFiles=20:4B][pt.x=0:4B][pt.y=0:4B][fNC=0:4B][fWide=1:4B]) に続けて、
/// UTF-16LE の NUL 終端ファイルパス列と末尾の追加 NUL 終端を格納する。
/// </summary>
public static class DropFilesCodec
{
    public const int HeaderSize = 20;

    public static byte[] Encode(IReadOnlyList<string> filePaths)
    {
        ArgumentNullException.ThrowIfNull(filePaths);

        if (filePaths.Count == 0)
        {
            throw new ArgumentException("ファイルパスが 1 件以上必要です。", nameof(filePaths));
        }

        int totalBytes = HeaderSize + 2; // ヘッダ + 末尾の追加 UTF-16 NUL 終端
        for (int i = 0; i < filePaths.Count; i++)
        {
            string path = filePaths[i];
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException($"ファイルパス[{i}]が空または空白のみです。", nameof(filePaths));
            }

            if (path.Contains('\0', StringComparison.Ordinal))
            {
                throw new ArgumentException($"ファイルパス[{i}]に NUL 文字を含めることはできません。", nameof(filePaths));
            }

            totalBytes = checked(totalBytes + Encoding.Unicode.GetByteCount(path) + 2);
        }

        byte[] buffer = new byte[totalBytes];
        Span<byte> span = buffer;

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), HeaderSize); // pFiles
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), 0);           // pt.x
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8, 4), 0);           // pt.y
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), 0u);        // fNC
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 1u);        // fWide (UTF-16LE)

        int offset = HeaderSize;
        for (int i = 0; i < filePaths.Count; i++)
        {
            int written = Encoding.Unicode.GetBytes(filePaths[i], span[offset..]);
            offset += written;
            // 各パスの NUL 終端 (2B) は配列初期化済みで 0x00, 0x00
            offset += 2;
        }

        return buffer;
    }

    public static IReadOnlyList<string> Decode(ReadOnlySpan<byte> dropFilesBytes)
    {
        if (dropFilesBytes.Length < HeaderSize)
        {
            throw new InvalidDataException(
                $"DROPFILES バッファが短すぎます。必要={HeaderSize}B 以上, 実際={dropFilesBytes.Length}B");
        }

        uint pFiles = BinaryPrimitives.ReadUInt32LittleEndian(dropFilesBytes.Slice(0, 4));
        uint fWide = BinaryPrimitives.ReadUInt32LittleEndian(dropFilesBytes.Slice(16, 4));

        if (pFiles < HeaderSize || pFiles >= (uint)dropFilesBytes.Length)
        {
            throw new InvalidDataException(
                $"DROPFILES の pFiles オフセットが不正です。pFiles={pFiles}, Length={dropFilesBytes.Length}");
        }

        ReadOnlySpan<byte> payload = dropFilesBytes[(int)pFiles..];
        return fWide != 0
            ? DecodeUtf16Paths(payload)
            : DecodeAnsiPaths(payload);
    }

    private static List<string> DecodeUtf16Paths(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2)
        {
            throw new InvalidDataException("DROPFILES の UTF-16 ペイロードが途中で切れています。");
        }

        var paths = new List<string>();
        int offset = 0;
        bool foundListTerminator = false;

        while (offset + 2 <= payload.Length)
        {
            ushort firstUnit = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2));
            if (firstUnit == 0)
            {
                foundListTerminator = true;
                break;
            }

            int start = offset;
            offset += 2;
            bool foundStringTerminator = false;

            while (offset + 2 <= payload.Length)
            {
                ushort unit = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2));
                if (unit == 0)
                {
                    string path = Encoding.Unicode.GetString(payload.Slice(start, offset - start));
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        throw new InvalidDataException("DROPFILES に空白のみのファイルパスが含まれています。");
                    }

                    paths.Add(path);
                    offset += 2;
                    foundStringTerminator = true;
                    break;
                }

                offset += 2;
            }

            if (!foundStringTerminator)
            {
                throw new InvalidDataException("DROPFILES の UTF-16 ファイルパスが NUL 終端されていません。");
            }
        }

        if (!foundListTerminator)
        {
            throw new InvalidDataException("DROPFILES の末尾二重 NUL 終端が不足しています。");
        }

        if (paths.Count == 0)
        {
            throw new InvalidDataException("DROPFILES にファイルパスが含まれていません。");
        }

        return paths;
    }

    private static List<string> DecodeAnsiPaths(ReadOnlySpan<byte> payload)
    {
        var paths = new List<string>();
        int offset = 0;
        bool foundListTerminator = false;

        while (offset < payload.Length)
        {
            if (payload[offset] == 0)
            {
                foundListTerminator = true;
                break;
            }

            int start = offset;
            int nulIndex = payload[start..].IndexOf((byte)0);
            if (nulIndex < 0)
            {
                throw new InvalidDataException("DROPFILES の ANSI ファイルパスが NUL 終端されていません。");
            }

            string path = Encoding.Latin1.GetString(payload.Slice(start, nulIndex));
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new InvalidDataException("DROPFILES に空白のみのファイルパスが含まれています。");
            }

            paths.Add(path);
            offset = start + nulIndex + 1;
        }

        if (!foundListTerminator)
        {
            throw new InvalidDataException("DROPFILES の末尾二重 NUL 終端が不足しています。");
        }

        if (paths.Count == 0)
        {
            throw new InvalidDataException("DROPFILES にファイルパスが含まれていません。");
        }

        return paths;
    }
}
