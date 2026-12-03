using System.Buffers.Binary;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Protocol.Tests;

public sealed class ProtocolMessageCodecTests
{
    public static TheoryData<ProtocolMessage> AllValidMessages => new()
    {
        new HeartbeatPingMessage(1_700_000_000_123),
        new HeartbeatPongMessage(1_700_000_000_456),
        new FocusEnterMessage(new PeerId("client-pc-01"), ScreenEdge.Left, 0.0),
        new FocusEnterMessage(new PeerId("子PC-日本語"), ScreenEdge.Right, 0.75),
        new FocusReturnMessage(new PeerId("client-pc-01"), ScreenEdge.Bottom, 1.0),
        new MouseMoveRelativeMessage(-120, 345),
        new MouseMoveRelativeMessage(int.MinValue, int.MaxValue),
        new MouseButtonMessage(MouseButton.Left, true),
        new MouseButtonMessage(MouseButton.XButton2, false),
        new MouseWheelMessage(120, -240),
        new KeyEventMessage(0x41, 0x1E, KeyFlags.None),
        new KeyEventMessage(0x24, 0x47, KeyFlags.Extended | KeyFlags.KeyUp),
        new ReleaseAllKeysMessage(),
        new AudioGateMessage(new PeerId("client-pc-01"), true),
        new AudioGateMessage(PeerId.Local, false),
    };

    [Theory]
    [MemberData(nameof(AllValidMessages))]
    public void ProtocolMessage_RoundtripsViaByteArrayAndSpan(ProtocolMessage original)
    {
        var bytes = ProtocolMessageCodec.Serialize(original);
        Assert.Equal(ProtocolMessageCodec.GetEncodedLength(original), bytes.Length);

        Span<byte> spanBuffer = stackalloc byte[bytes.Length];
        var written = ProtocolMessageCodec.Serialize(original, spanBuffer);
        Assert.Equal(bytes.Length, written);
        Assert.True(spanBuffer.SequenceEqual(bytes));

        var decoded = ProtocolMessageCodec.Deserialize(bytes);
        Assert.Equal(original, decoded);
    }

    [Fact]
    public void Serialize_ThrowsWhenDestinationSpanTooSmall()
    {
        var message = new MouseMoveRelativeMessage(10, 20);
        var tooSmall = new byte[ProtocolMessageCodec.GetEncodedLength(message) - 1];

        Assert.Throws<ArgumentException>(() => ProtocolMessageCodec.Serialize(message, tooSmall));
    }

    [Fact]
    public void Deserialize_ThrowsOnEmptyPayload()
    {
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(ReadOnlySpan<byte>.Empty));
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x01)] // ClientHello はハンドシェイク専用
    [InlineData(0xFF)]
    public void Deserialize_ThrowsOnUnknownOrUnsupportedMessageType(byte rawType)
    {
        byte[] payload = [rawType, 0x00, 0x00];
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(payload));
    }

    [Theory]
    [MemberData(nameof(AllValidMessages))]
    public void Deserialize_ThrowsOnTruncatedPayload(ProtocolMessage message)
    {
        var encoded = ProtocolMessageCodec.Serialize(message);
        for (var truncatedLength = 1; truncatedLength < encoded.Length; truncatedLength++)
        {
            var len = truncatedLength;
            Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(encoded.AsSpan(0, len)));
        }
    }

    [Theory]
    [MemberData(nameof(AllValidMessages))]
    public void Deserialize_ThrowsOnTrailingBytes(ProtocolMessage message)
    {
        var encoded = ProtocolMessageCodec.Serialize(message);
        var extended = new byte[encoded.Length + 1];
        encoded.CopyTo(extended, 0);
        extended[^1] = 0xAA;

        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(extended));
    }

    [Fact]
    public void Deserialize_ThrowsOnCorruptedFieldValues()
    {
        // 不正な MouseButton (99)
        Assert.Throws<InvalidDataException>(() =>
            ProtocolMessageCodec.Deserialize([(byte)MessageType.MouseButton, 99, 1]));

        // 不正な bool (2)
        Assert.Throws<InvalidDataException>(() =>
            ProtocolMessageCodec.Deserialize([(byte)MessageType.MouseButton, (byte)MouseButton.Left, 2]));

        // 不正な KeyFlags ビット (0x0004)
        byte[] badKeyEvent = [(byte)MessageType.KeyEvent, 0x00, 0x41, 0x00, 0x1E, 0x00, 0x04];
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(badKeyEvent));

        // 不正な ScreenEdge (9)
        var validFocus = ProtocolMessageCodec.Serialize(new FocusEnterMessage(new PeerId("c1"), ScreenEdge.Left, 0.5));
        validFocus[1 + 2 + 2] = 9;
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(validFocus));

        // 範囲外の NormalizedPosition (1.5 / NaN)
        var outOfRangeFocus = ProtocolMessageCodec.Serialize(new FocusEnterMessage(new PeerId("c1"), ScreenEdge.Left, 0.5));
        BinaryPrimitives.WriteDoubleBigEndian(outOfRangeFocus.AsSpan(^8), 1.5);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(outOfRangeFocus));

        BinaryPrimitives.WriteDoubleBigEndian(outOfRangeFocus.AsSpan(^8), double.NaN);
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(outOfRangeFocus));

        // 不正な UTF-8 PeerId
        byte[] badUtf8AudioGate = [(byte)MessageType.AudioGate, 0x00, 0x02, 0xFF, 0xFE, 0x01];
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(badUtf8AudioGate));

        // 空白のみ PeerId
        byte[] whitespaceAudioGate = [(byte)MessageType.AudioGate, 0x00, 0x02, (byte)' ', (byte)' ', 0x01];
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(whitespaceAudioGate));

        // 長さ 0 の PeerId
        byte[] emptyPeerAudioGate = [(byte)MessageType.AudioGate, 0x00, 0x00, 0x01];
        Assert.Throws<InvalidDataException>(() => ProtocolMessageCodec.Deserialize(emptyPeerAudioGate));
    }

    [Fact]
    public void MediaFrameHeaderCodec_Roundtrips20ByteBigEndianLayout()
    {
        var header = new MediaFrameHeader(
            SessionId: 0x1234_5678,
            StreamId: 3,
            MediaKind: MediaKind.Audio,
            CodecId: CodecId.PcmS16Le,
            Flags: 0x05,
            SequenceNumber: 0x9ABC_DEF0,
            TimestampMicroseconds: 1_234_567_890_123L);

        var bytes = MediaFrameHeaderCodec.Serialize(in header);
        Assert.Equal(20, bytes.Length);
        Assert.Equal(MediaFrameHeaderCodec.HeaderSize, bytes.Length);

        // ビッグエンディアン配置を直接検証
        Assert.Equal(0x1234_5678u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(0, 4)));
        Assert.Equal(3, bytes[4]);
        Assert.Equal((byte)MediaKind.Audio, bytes[5]);
        Assert.Equal((byte)CodecId.PcmS16Le, bytes[6]);
        Assert.Equal(0x05, bytes[7]);
        Assert.Equal(0x9ABC_DEF0u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8, 4)));
        Assert.Equal(1_234_567_890_123L, BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(12, 8)));

        var decoded = MediaFrameHeaderCodec.Deserialize(bytes);
        Assert.Equal(header, decoded);
    }

    [Fact]
    public void MediaFrameHeaderCodec_RejectsTruncatedAndCorruptedHeaders()
    {
        Assert.Throws<InvalidDataException>(() => MediaFrameHeaderCodec.Deserialize(new byte[19]));

        var valid = MediaFrameHeaderCodec.Serialize(new MediaFrameHeader(
            1, 0, MediaKind.Video, CodecId.H264, 0, 1, 100));

        var badKind = valid.ToArray();
        badKind[5] = 0x99;
        Assert.Throws<InvalidDataException>(() => MediaFrameHeaderCodec.Deserialize(badKind));

        var badCodec = valid.ToArray();
        badCodec[6] = 0x99;
        Assert.Throws<InvalidDataException>(() => MediaFrameHeaderCodec.Deserialize(badCodec));
    }
}
