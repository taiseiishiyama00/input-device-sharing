using System.Buffers.Binary;
using System.Text;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Protocol.Tests;

public sealed class ClipboardProtocolCodecTests
{
    private const string SampleSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private static readonly Guid SampleTransferId = Guid.Parse("12345678-9abc-def0-1234-56789abcdef0");

    [Fact]
    public void ClipboardUpdateMessage_TextRoundtripsAndMatchesWireFormat()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("こんにちはクリップボード\r\nLine 2 🎉");
        var original = new ClipboardUpdateMessage(ClipboardPayloadKind.Text, SampleSha256, payloadBytes);

        var encoded = RoundtripBytesAndSpan(original);
        Assert.Equal((byte)MessageType.ClipboardUpdate, encoded[0]);
        Assert.Equal((byte)ClipboardPayloadKind.Text, encoded[1]);
        Assert.Equal((ushort)SampleSha256.Length, BinaryPrimitives.ReadUInt16BigEndian(encoded.AsSpan(2, 2)));
        var payloadLenOffset = 1 + 1 + 2 + SampleSha256.Length;
        Assert.Equal(payloadBytes.Length, BinaryPrimitives.ReadInt32BigEndian(encoded.AsSpan(payloadLenOffset, 4)));

        var decoded = Assert.IsType<ClipboardUpdateMessage>(ProtocolMessageCodec.Deserialize(encoded));
        Assert.Equal(original.Kind, decoded.Kind);
        Assert.Equal(original.Sha256Hex, decoded.Sha256Hex);
        Assert.True(original.Payload.Span.SequenceEqual(decoded.Payload.Span));
    }

    [Theory]
    [InlineData(ClipboardPayloadKind.PngImage, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })]
    [InlineData(ClipboardPayloadKind.FileDropList, new byte[] { 0x01, 0x02, 0x03 })]
    [InlineData(ClipboardPayloadKind.Text, new byte[0])]
    public void ClipboardUpdateMessage_AllKindsAndEmptyPayloadRoundtrip(ClipboardPayloadKind kind, byte[] payload)
    {
        var original = new ClipboardUpdateMessage(kind, payload.Length == 0 ? string.Empty : SampleSha256, payload);

        var encoded = RoundtripBytesAndSpan(original);
        var decoded = Assert.IsType<ClipboardUpdateMessage>(ProtocolMessageCodec.Deserialize(encoded));

        Assert.Equal(original.Kind, decoded.Kind);
        Assert.Equal(original.Sha256Hex, decoded.Sha256Hex);
        Assert.True(original.Payload.Span.SequenceEqual(decoded.Payload.Span));
    }

    [Fact]
    public void ClipboardTransferStartMessage_MultiEntryUnicodeRoundtripsAndMatchesWireFormat()
    {
        ClipboardFileEntryDescriptor[] entries =
        [
            new("ドキュメント", 0, IsDirectory: true),
            new("ドキュメント/設計書_v2.pdf", 2_048_576, IsDirectory: false),
            new("src/日本語フォルダ/テスト😀.txt", 128, IsDirectory: false),
            new("empty-dir/sub", 0, IsDirectory: true),
        ];
        var original = new ClipboardTransferStartMessage(
            SampleTransferId,
            ClipboardPayloadKind.FileDropList,
            SampleSha256,
            TotalBytes: 5_000_000_000L,
            entries);

        var encoded = RoundtripBytesAndSpan(original);
        Assert.Equal((byte)MessageType.ClipboardTransferStart, encoded[0]);
        Assert.Equal(SampleTransferId, new Guid(encoded.AsSpan(1, 16), bigEndian: true));
        Assert.Equal((byte)ClipboardPayloadKind.FileDropList, encoded[17]);

        var shaLen = BinaryPrimitives.ReadUInt16BigEndian(encoded.AsSpan(18, 2));
        Assert.Equal(SampleSha256.Length, shaLen);
        var afterSha = 20 + shaLen;
        Assert.Equal(5_000_000_000L, BinaryPrimitives.ReadInt64BigEndian(encoded.AsSpan(afterSha, 8)));
        Assert.Equal(entries.Length, BinaryPrimitives.ReadInt32BigEndian(encoded.AsSpan(afterSha + 8, 4)));

        var decoded = Assert.IsType<ClipboardTransferStartMessage>(ProtocolMessageCodec.Deserialize(encoded));
        Assert.Equal(original.TransferId, decoded.TransferId);
        Assert.Equal(original.Kind, decoded.Kind);
        Assert.Equal(original.OverallSha256Hex, decoded.OverallSha256Hex);
        Assert.Equal(original.TotalBytes, decoded.TotalBytes);
        Assert.Equal(original.Entries, decoded.Entries);
    }

    [Fact]
    public void ClipboardTransferStartMessage_EmptyEntriesRoundtrips()
    {
        var original = new ClipboardTransferStartMessage(
            SampleTransferId,
            ClipboardPayloadKind.FileDropList,
            string.Empty,
            TotalBytes: 0,
            Array.Empty<ClipboardFileEntryDescriptor>());

        var encoded = RoundtripBytesAndSpan(original);
        var decoded = Assert.IsType<ClipboardTransferStartMessage>(ProtocolMessageCodec.Deserialize(encoded));

        Assert.Equal(original.TransferId, decoded.TransferId);
        Assert.Equal(original.Kind, decoded.Kind);
        Assert.Equal(string.Empty, decoded.OverallSha256Hex);
        Assert.Equal(0, decoded.TotalBytes);
        Assert.Empty(decoded.Entries);
    }

    [Fact]
    public void ClipboardTransferChunkMessage_64KiBChunkRoundtripsAndMatchesWireFormat()
    {
        var chunk = new byte[ProtocolConstants.DefaultClipboardChunkSize];
        for (var i = 0; i < chunk.Length; i++)
        {
            chunk[i] = (byte)(i * 31 + 7);
        }

        const long largeOffset = 3L * 1024 * 1024 * 1024 + 65_536;
        var original = new ClipboardTransferChunkMessage(SampleTransferId, EntryIndex: 42, Offset: largeOffset, chunk);

        var encoded = RoundtripBytesAndSpan(original);
        Assert.Equal((byte)MessageType.ClipboardTransferChunk, encoded[0]);
        Assert.Equal(SampleTransferId, new Guid(encoded.AsSpan(1, 16), bigEndian: true));
        Assert.Equal(42, BinaryPrimitives.ReadInt32BigEndian(encoded.AsSpan(17, 4)));
        Assert.Equal(largeOffset, BinaryPrimitives.ReadInt64BigEndian(encoded.AsSpan(21, 8)));
        Assert.Equal(chunk.Length, BinaryPrimitives.ReadInt32BigEndian(encoded.AsSpan(29, 4)));

        var decoded = Assert.IsType<ClipboardTransferChunkMessage>(ProtocolMessageCodec.Deserialize(encoded));
        Assert.Equal(original.TransferId, decoded.TransferId);
        Assert.Equal(original.EntryIndex, decoded.EntryIndex);
        Assert.Equal(original.Offset, decoded.Offset);
        Assert.True(original.Data.Span.SequenceEqual(decoded.Data.Span));
    }

    [Fact]
    public void ClipboardTransferChunkMessage_EmptyFileChunkRoundtrips()
    {
        var original = new ClipboardTransferChunkMessage(SampleTransferId, EntryIndex: 0, Offset: 0, ReadOnlyMemory<byte>.Empty);

        var encoded = RoundtripBytesAndSpan(original);
        var decoded = Assert.IsType<ClipboardTransferChunkMessage>(ProtocolMessageCodec.Deserialize(encoded));

        Assert.Equal(original.TransferId, decoded.TransferId);
        Assert.Equal(0, decoded.EntryIndex);
        Assert.Equal(0, decoded.Offset);
        Assert.True(decoded.Data.IsEmpty);
    }

    [Theory]
    [InlineData(SampleSha256)]
    [InlineData("")]
    public void ClipboardTransferCompleteMessage_Roundtrips(string sha256Hex)
    {
        var original = new ClipboardTransferCompleteMessage(SampleTransferId, sha256Hex);

        var encoded = RoundtripBytesAndSpan(original);
        Assert.Equal((byte)MessageType.ClipboardTransferComplete, encoded[0]);
        Assert.Equal(SampleTransferId, new Guid(encoded.AsSpan(1, 16), bigEndian: true));

        var decoded = Assert.IsType<ClipboardTransferCompleteMessage>(ProtocolMessageCodec.Deserialize(encoded));
        Assert.Equal(original, decoded);
    }

    [Theory]
    [InlineData("")]
    [InlineData("User cancelled transfer")]
    [InlineData("上限超過のためキャンセルしました（100 MiB 超）")]
    public void ClipboardTransferCancelMessage_EmptyAndNonEmptyReasonRoundtrip(string reason)
    {
        var original = new ClipboardTransferCancelMessage(SampleTransferId, reason);

        var encoded = RoundtripBytesAndSpan(original);
        Assert.Equal((byte)MessageType.ClipboardTransferCancel, encoded[0]);
        Assert.Equal(SampleTransferId, new Guid(encoded.AsSpan(1, 16), bigEndian: true));

        var decoded = Assert.IsType<ClipboardTransferCancelMessage>(ProtocolMessageCodec.Deserialize(encoded));
        Assert.Equal(original, decoded);
    }

    public static TheoryData<ProtocolMessage> AllClipboardMessages => new()
    {
        new ClipboardUpdateMessage(ClipboardPayloadKind.Text, SampleSha256, Encoding.UTF8.GetBytes("hello")),
        new ClipboardTransferStartMessage(
            SampleTransferId,
            ClipboardPayloadKind.FileDropList,
            SampleSha256,
            1024,
            [
                new ClipboardFileEntryDescriptor("folder", 0, true),
                new ClipboardFileEntryDescriptor("folder/file.bin", 1024, false),
            ]),
        new ClipboardTransferChunkMessage(SampleTransferId, 1, 512, new byte[] { 1, 2, 3, 4 }),
        new ClipboardTransferCompleteMessage(SampleTransferId, SampleSha256),
        new ClipboardTransferCancelMessage(SampleTransferId, "cancelled"),
        new ClipboardTransferCancelMessage(SampleTransferId, string.Empty),
    };

    [Theory]
    [MemberData(nameof(AllClipboardMessages))]
    public void Deserialize_ThrowsOnEveryTruncatedLength(ProtocolMessage message)
    {
        var encoded = ProtocolMessageCodec.Serialize(message);
        for (var truncatedLength = 1; truncatedLength < encoded.Length; truncatedLength++)
        {
            var len = truncatedLength;
            Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(encoded.AsSpan(0, len)));
        }
    }

    [Theory]
    [MemberData(nameof(AllClipboardMessages))]
    public void Deserialize_ThrowsOnTrailingExtraBytes(ProtocolMessage message)
    {
        var encoded = ProtocolMessageCodec.Serialize(message);
        var extended = new byte[encoded.Length + 1];
        encoded.CopyTo(extended, 0);
        extended[^1] = 0x55;

        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(extended));
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)4)]
    [InlineData((byte)255)]
    public void Deserialize_ThrowsOnInvalidClipboardPayloadKind(byte invalidKind)
    {
        var update = ProtocolMessageCodec.Serialize(
            new ClipboardUpdateMessage(ClipboardPayloadKind.Text, SampleSha256, new byte[] { 0x41 }));
        update[1] = invalidKind;
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(update));

        var start = ProtocolMessageCodec.Serialize(
            new ClipboardTransferStartMessage(
                SampleTransferId,
                ClipboardPayloadKind.FileDropList,
                SampleSha256,
                10,
                [new ClipboardFileEntryDescriptor("a.txt", 10, false)]));
        start[17] = invalidKind;
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(start));
    }

    [Fact]
    public void Deserialize_ClipboardTransferStart_RejectsNegativeAndInvalidFields()
    {
        var valid = ProtocolMessageCodec.Serialize(
            new ClipboardTransferStartMessage(
                SampleTransferId,
                ClipboardPayloadKind.FileDropList,
                "abcd",
                100,
                [new ClipboardFileEntryDescriptor("a.txt", 100, false)]));

        // [0]=Type, [1..17]=Guid, [17]=Kind, [18..20]=ShaLen(4), [20..24]="abcd",
        // [24..32]=TotalBytes, [32..36]=EntryCount,
        // [36..38]=RelPathLen(5), [38..43]="a.txt", [43..51]=SizeBytes, [51]=IsDirectory

        // 負の TotalBytes
        var negTotal = valid.ToArray();
        BinaryPrimitives.WriteInt64BigEndian(negTotal.AsSpan(24, 8), -1);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(negTotal));

        // 負の EntryCount
        var negCount = valid.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(negCount.AsSpan(32, 4), -1);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(negCount));

        // 上限超過の EntryCount (100_001)
        var overCount = valid.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(overCount.AsSpan(32, 4), ProtocolMessageCodec.MaxClipboardEntries + 1);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(overCount));

        // 短いフレームで巨大な EntryCount (100_000) を主張するケース（DoS 防御）
        var hugeCount = valid.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(hugeCount.AsSpan(32, 4), ProtocolMessageCodec.MaxClipboardEntries);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(hugeCount));

        // 負の Entry.SizeBytes
        var negEntrySize = valid.ToArray();
        BinaryPrimitives.WriteInt64BigEndian(negEntrySize.AsSpan(43, 8), -10);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(negEntrySize));

        // 不正な IsDirectory bool (2)
        var badBool = valid.ToArray();
        badBool[51] = 2;
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(badBool));

        // 空白のみの RelativePath
        var whitespacePath = valid.ToArray();
        whitespacePath[38] = (byte)' ';
        whitespacePath[39] = (byte)' ';
        whitespacePath[40] = (byte)' ';
        whitespacePath[41] = (byte)' ';
        whitespacePath[42] = (byte)' ';
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(whitespacePath));

        // 空の RelativePath (RelPathLen = 0)
        var emptyPath = new byte[valid.Length - 5];
        valid.AsSpan(0, 36).CopyTo(emptyPath);
        BinaryPrimitives.WriteUInt16BigEndian(emptyPath.AsSpan(36, 2), 0);
        valid.AsSpan(43).CopyTo(emptyPath.AsSpan(38));
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(emptyPath));
    }

    [Fact]
    public void Deserialize_ClipboardTransferChunk_RejectsNegativeAndOversizeFields()
    {
        var valid = ProtocolMessageCodec.Serialize(
            new ClipboardTransferChunkMessage(SampleTransferId, 0, 0, new byte[] { 1, 2, 3 }));

        // [0]=Type, [1..17]=Guid, [17..21]=EntryIndex, [21..29]=Offset, [29..33]=DataLen, [33..36]=Data

        // 負の EntryIndex
        var negIndex = valid.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(negIndex.AsSpan(17, 4), -1);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(negIndex));

        // 負の Offset
        var negOffset = valid.ToArray();
        BinaryPrimitives.WriteInt64BigEndian(negOffset.AsSpan(21, 8), -1);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(negOffset));

        // 負の DataLen
        var negDataLen = valid.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(negDataLen.AsSpan(29, 4), -1);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(negDataLen));

        // 上限超過の DataLen (DefaultMaxClipboardBytes + 1)
        var overDataLen = valid.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(overDataLen.AsSpan(29, 4), ProtocolConstants.DefaultMaxClipboardBytes + 1);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(overDataLen));
    }

    [Fact]
    public void Deserialize_RejectsOversizePayloadAndSha256Hex()
    {
        // ClipboardUpdate の PayloadLen 上限超過
        var update = ProtocolMessageCodec.Serialize(
            new ClipboardUpdateMessage(ClipboardPayloadKind.Text, "abcd", new byte[] { 0x41 }));
        // [0]=Type, [1]=Kind, [2..4]=ShaLen(4), [4..8]="abcd", [8..12]=PayloadLen
        var negPayloadLen = update.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(negPayloadLen.AsSpan(8, 4), -1);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(negPayloadLen));

        var overPayloadLen = update.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(overPayloadLen.AsSpan(8, 4), ProtocolConstants.DefaultMaxClipboardBytes + 1);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(overPayloadLen));

        // Sha256Len > 128 (ClipboardUpdate)
        var overShaUpdate = new byte[1 + 1 + 2 + 129 + 4];
        overShaUpdate[0] = (byte)MessageType.ClipboardUpdate;
        overShaUpdate[1] = (byte)ClipboardPayloadKind.Text;
        BinaryPrimitives.WriteUInt16BigEndian(overShaUpdate.AsSpan(2, 2), 129);
        Array.Fill(overShaUpdate, (byte)'a', 4, 129);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(overShaUpdate));

        // Sha256Len > 128 (ClipboardTransferComplete)
        var overShaComplete = new byte[1 + 16 + 2 + 129];
        overShaComplete[0] = (byte)MessageType.ClipboardTransferComplete;
        BinaryPrimitives.WriteUInt16BigEndian(overShaComplete.AsSpan(17, 2), 129);
        Array.Fill(overShaComplete, (byte)'a', 19, 129);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(overShaComplete));
    }

    [Fact]
    public void Deserialize_RejectsInvalidUtf8InAllStringFields()
    {
        // ClipboardUpdate.Sha256Hex
        var badUpdate = ProtocolMessageCodec.Serialize(
            new ClipboardUpdateMessage(ClipboardPayloadKind.Text, "ab", new byte[] { 0x01 }));
        badUpdate[4] = 0xFF;
        badUpdate[5] = 0xFE;
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(badUpdate));

        // ClipboardTransferStart.OverallSha256Hex
        var badStartSha = ProtocolMessageCodec.Serialize(
            new ClipboardTransferStartMessage(
                SampleTransferId,
                ClipboardPayloadKind.FileDropList,
                "ab",
                1,
                [new ClipboardFileEntryDescriptor("ok", 1, false)]));
        badStartSha[20] = 0xC0;
        badStartSha[21] = 0xAF;
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(badStartSha));

        // ClipboardTransferStart.Entries[0].RelativePath
        var badStartPath = ProtocolMessageCodec.Serialize(
            new ClipboardTransferStartMessage(
                SampleTransferId,
                ClipboardPayloadKind.FileDropList,
                "ab",
                1,
                [new ClipboardFileEntryDescriptor("ok", 1, false)]));
        // [0]=Type, [1..17]=Guid, [17]=Kind, [18..20]=ShaLen(2), [20..22]="ab",
        // [22..30]=TotalBytes, [30..34]=EntryCount, [34..36]=RelPathLen(2), [36..38]="ok"
        badStartPath[36] = 0xFF;
        badStartPath[37] = 0xFE;
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(badStartPath));

        // ClipboardTransferComplete.OverallSha256Hex
        var badComplete = ProtocolMessageCodec.Serialize(
            new ClipboardTransferCompleteMessage(SampleTransferId, "ab"));
        badComplete[19] = 0xE2;
        badComplete[20] = 0x28;
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(badComplete));

        // ClipboardTransferCancel.Reason
        var badCancel = ProtocolMessageCodec.Serialize(
            new ClipboardTransferCancelMessage(SampleTransferId, "ab"));
        badCancel[19] = 0xFF;
        badCancel[20] = 0xFE;
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(badCancel));
    }

    [Fact]
    public void Serialize_RejectsInvalidInputsAndOversizeValues()
    {
        // 不正な ClipboardPayloadKind
        Assert.Throws<ArgumentOutOfRangeException>(() => ProtocolMessageCodec.Serialize(
            new ClipboardUpdateMessage((ClipboardPayloadKind)99, SampleSha256, ReadOnlyMemory<byte>.Empty)));

        // Sha256Hex 上限超過 (> 128B)
        Assert.Throws<ArgumentOutOfRangeException>(() => ProtocolMessageCodec.Serialize(
            new ClipboardUpdateMessage(ClipboardPayloadKind.Text, new string('a', 129), ReadOnlyMemory<byte>.Empty)));

        // Payload 上限超過 (DefaultMaxClipboardBytes + 1)
        var oversize = new byte[ProtocolConstants.DefaultMaxClipboardBytes + 1];
        Assert.Throws<ArgumentOutOfRangeException>(() => ProtocolMessageCodec.Serialize(
            new ClipboardUpdateMessage(ClipboardPayloadKind.PngImage, SampleSha256, oversize)));

        // Chunk Data 上限超過
        Assert.Throws<ArgumentOutOfRangeException>(() => ProtocolMessageCodec.Serialize(
            new ClipboardTransferChunkMessage(SampleTransferId, 0, 0, oversize)));

        // 負の TotalBytes / SizeBytes / EntryIndex / Offset
        Assert.Throws<ArgumentOutOfRangeException>(() => ProtocolMessageCodec.Serialize(
            new ClipboardTransferStartMessage(SampleTransferId, ClipboardPayloadKind.FileDropList, SampleSha256, -1, [])));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProtocolMessageCodec.Serialize(
            new ClipboardTransferStartMessage(
                SampleTransferId,
                ClipboardPayloadKind.FileDropList,
                SampleSha256,
                0,
                [new ClipboardFileEntryDescriptor("a.txt", -1, false)])));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProtocolMessageCodec.Serialize(
            new ClipboardTransferChunkMessage(SampleTransferId, -1, 0, ReadOnlyMemory<byte>.Empty)));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProtocolMessageCodec.Serialize(
            new ClipboardTransferChunkMessage(SampleTransferId, 0, -1, ReadOnlyMemory<byte>.Empty)));

        // 空・空白 RelativePath
        Assert.Throws<ArgumentException>(() => ProtocolMessageCodec.Serialize(
            new ClipboardTransferStartMessage(
                SampleTransferId,
                ClipboardPayloadKind.FileDropList,
                SampleSha256,
                0,
                [new ClipboardFileEntryDescriptor(string.Empty, 0, false)])));
        Assert.Throws<ArgumentException>(() => ProtocolMessageCodec.Serialize(
            new ClipboardTransferStartMessage(
                SampleTransferId,
                ClipboardPayloadKind.FileDropList,
                SampleSha256,
                0,
                [new ClipboardFileEntryDescriptor("   ", 0, false)])));

        // バッファ不足
        var validCancel = new ClipboardTransferCancelMessage(SampleTransferId, "timeout");
        var tooSmall = new byte[ProtocolMessageCodec.GetEncodedLength(validCancel) - 1];
        Assert.Throws<ArgumentException>(() => ProtocolMessageCodec.Serialize(validCancel, tooSmall));
    }

    private static byte[] RoundtripBytesAndSpan(ProtocolMessage message)
    {
        var bytes = ProtocolMessageCodec.Serialize(message);
        Assert.Equal(ProtocolMessageCodec.GetEncodedLength(message), bytes.Length);

        var spanBuffer = new byte[bytes.Length];
        var written = ProtocolMessageCodec.Serialize(message, spanBuffer);
        Assert.Equal(bytes.Length, written);
        Assert.True(spanBuffer.AsSpan().SequenceEqual(bytes));

        return bytes;
    }
}
