using System.Buffers.Binary;

namespace InputDeviceSharing.Protocol;

/// <summary>
/// <see cref="MediaFrameHeader"/> の 20 バイト固定長ビッグエンディアンコーデック。
/// </summary>
public static class MediaFrameHeaderCodec
{
    public const int HeaderSize = 20;

    public static byte[] Serialize(in MediaFrameHeader header)
    {
        var buffer = new byte[HeaderSize];
        Serialize(in header, buffer);
        return buffer;
    }

    public static void Serialize(in MediaFrameHeader header, Span<byte> destination)
    {
        if (destination.Length < HeaderSize)
        {
            throw new ArgumentException(
                $"出力バッファが不足しています。必要={HeaderSize}B, 指定={destination.Length}B",
                nameof(destination));
        }

        if (!Enum.IsDefined(header.MediaKind))
        {
            throw new ArgumentOutOfRangeException(nameof(header), $"不正な MediaKind です: {header.MediaKind}");
        }

        if (!Enum.IsDefined(header.CodecId))
        {
            throw new ArgumentOutOfRangeException(nameof(header), $"不正な CodecId です: {header.CodecId}");
        }

        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(0, 4), header.SessionId);
        destination[4] = header.StreamId;
        destination[5] = (byte)header.MediaKind;
        destination[6] = (byte)header.CodecId;
        destination[7] = header.Flags;
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), header.SequenceNumber);
        BinaryPrimitives.WriteInt64BigEndian(destination.Slice(12, 8), header.TimestampMicroseconds);
    }

    public static MediaFrameHeader Deserialize(ReadOnlySpan<byte> source)
    {
        if (source.Length < HeaderSize)
        {
            throw new InvalidDataException(
                $"MediaFrameHeader のバイト長が不足しています。必要={HeaderSize}B, 実際={source.Length}B");
        }

        var sessionId = BinaryPrimitives.ReadUInt32BigEndian(source.Slice(0, 4));
        var streamId = source[4];
        var mediaKind = (MediaKind)source[5];
        var codecId = (CodecId)source[6];
        var flags = source[7];
        var sequenceNumber = BinaryPrimitives.ReadUInt32BigEndian(source.Slice(8, 4));
        var timestampMicroseconds = BinaryPrimitives.ReadInt64BigEndian(source.Slice(12, 8));

        if (!Enum.IsDefined(mediaKind))
        {
            throw new InvalidDataException($"不正な MediaKind 値です: {source[5]}");
        }

        if (!Enum.IsDefined(codecId))
        {
            throw new InvalidDataException($"不正な CodecId 値です: {source[6]}");
        }

        return new MediaFrameHeader(
            sessionId,
            streamId,
            mediaKind,
            codecId,
            flags,
            sequenceNumber,
            timestampMicroseconds);
    }
}
