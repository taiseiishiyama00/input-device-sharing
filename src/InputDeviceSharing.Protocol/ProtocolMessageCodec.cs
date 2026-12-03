using System.Buffers.Binary;
using System.Text;

namespace InputDeviceSharing.Protocol;

/// <summary>
/// <see cref="ProtocolMessage"/> のバイナリシリアライズ・デシリアライズを行うコーデック。
/// 全マルチバイト数値はビッグエンディアンでエンコードする。
/// </summary>
public static class ProtocolMessageCodec
{
    public const int MaxPeerIdBytes = 256;

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private const ushort AllowedKeyFlagsMask = (ushort)(KeyFlags.Extended | KeyFlags.KeyUp);

    public static int GetEncodedLength(ProtocolMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        return message switch
        {
            HeartbeatPingMessage => 1 + sizeof(long),
            HeartbeatPongMessage => 1 + sizeof(long),
            FocusEnterMessage m => 1 + sizeof(ushort) + GetValidatedPeerIdByteCount(m.TargetPeerId) + 1 + sizeof(double),
            FocusReturnMessage m => 1 + sizeof(ushort) + GetValidatedPeerIdByteCount(m.SourcePeerId) + 1 + sizeof(double),
            MouseMoveRelativeMessage => 1 + sizeof(int) + sizeof(int),
            MouseButtonMessage => 1 + 1 + 1,
            MouseWheelMessage => 1 + sizeof(int) + sizeof(int),
            KeyEventMessage => 1 + sizeof(ushort) + sizeof(ushort) + sizeof(ushort),
            ReleaseAllKeysMessage => 1,
            AudioGateMessage m => 1 + sizeof(ushort) + GetValidatedPeerIdByteCount(m.TargetPeerId) + 1,
            _ => throw new NotSupportedException($"未対応のメッセージ型です: {message.GetType().Name}"),
        };
    }

    public static byte[] Serialize(ProtocolMessage message)
    {
        var length = GetEncodedLength(message);
        var buffer = new byte[length];
        Serialize(message, buffer);
        return buffer;
    }

    public static int Serialize(ProtocolMessage message, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(message);

        var requiredLength = GetEncodedLength(message);
        if (destination.Length < requiredLength)
        {
            throw new ArgumentException(
                $"出力バッファが不足しています。必要={requiredLength}B, 指定={destination.Length}B",
                nameof(destination));
        }

        destination[0] = (byte)message.Type;
        var offset = 1;

        switch (message)
        {
            case HeartbeatPingMessage m:
                BinaryPrimitives.WriteInt64BigEndian(destination.Slice(offset, sizeof(long)), m.TimestampUnixMs);
                offset += sizeof(long);
                break;

            case HeartbeatPongMessage m:
                BinaryPrimitives.WriteInt64BigEndian(destination.Slice(offset, sizeof(long)), m.TimestampUnixMs);
                offset += sizeof(long);
                break;

            case FocusEnterMessage m:
                ValidateScreenEdge(m.EntryEdge);
                ValidateNormalizedPosition(m.NormalizedPosition);
                offset += WritePeerId(m.TargetPeerId, destination.Slice(offset));
                destination[offset++] = (byte)m.EntryEdge;
                BinaryPrimitives.WriteDoubleBigEndian(destination.Slice(offset, sizeof(double)), m.NormalizedPosition);
                offset += sizeof(double);
                break;

            case FocusReturnMessage m:
                ValidateScreenEdge(m.ExitEdge);
                ValidateNormalizedPosition(m.NormalizedPosition);
                offset += WritePeerId(m.SourcePeerId, destination.Slice(offset));
                destination[offset++] = (byte)m.ExitEdge;
                BinaryPrimitives.WriteDoubleBigEndian(destination.Slice(offset, sizeof(double)), m.NormalizedPosition);
                offset += sizeof(double);
                break;

            case MouseMoveRelativeMessage m:
                BinaryPrimitives.WriteInt32BigEndian(destination.Slice(offset, sizeof(int)), m.DeltaX);
                offset += sizeof(int);
                BinaryPrimitives.WriteInt32BigEndian(destination.Slice(offset, sizeof(int)), m.DeltaY);
                offset += sizeof(int);
                break;

            case MouseButtonMessage m:
                ValidateMouseButton(m.Button);
                destination[offset++] = (byte)m.Button;
                destination[offset++] = m.IsDown ? (byte)1 : (byte)0;
                break;

            case MouseWheelMessage m:
                BinaryPrimitives.WriteInt32BigEndian(destination.Slice(offset, sizeof(int)), m.DeltaX);
                offset += sizeof(int);
                BinaryPrimitives.WriteInt32BigEndian(destination.Slice(offset, sizeof(int)), m.DeltaY);
                offset += sizeof(int);
                break;

            case KeyEventMessage m:
                ValidateKeyFlags(m.Flags);
                BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(offset, sizeof(ushort)), m.VirtualKey);
                offset += sizeof(ushort);
                BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(offset, sizeof(ushort)), m.ScanCode);
                offset += sizeof(ushort);
                BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(offset, sizeof(ushort)), (ushort)m.Flags);
                offset += sizeof(ushort);
                break;

            case ReleaseAllKeysMessage:
                break;

            case AudioGateMessage m:
                offset += WritePeerId(m.TargetPeerId, destination.Slice(offset));
                destination[offset++] = m.IsActive ? (byte)1 : (byte)0;
                break;

            default:
                throw new NotSupportedException($"未対応のメッセージ型です: {message.GetType().Name}");
        }

        return offset;
    }

    public static ProtocolMessage Deserialize(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            throw new InvalidDataException("メッセージペイロードが空です。");
        }

        var messageType = (MessageType)payload[0];
        var body = payload.Slice(1);

        return messageType switch
        {
            MessageType.HeartbeatPing => DeserializeHeartbeatPing(body),
            MessageType.HeartbeatPong => DeserializeHeartbeatPong(body),
            MessageType.FocusEnter => DeserializeFocusEnter(body),
            MessageType.FocusReturn => DeserializeFocusReturn(body),
            MessageType.MouseMoveRelative => DeserializeMouseMoveRelative(body),
            MessageType.MouseButton => DeserializeMouseButton(body),
            MessageType.MouseWheel => DeserializeMouseWheel(body),
            MessageType.KeyEvent => DeserializeKeyEvent(body),
            MessageType.ReleaseAllKeys => DeserializeReleaseAllKeys(body),
            MessageType.AudioGate => DeserializeAudioGate(body),
            _ => throw new InvalidDataException($"未知または未対応のメッセージ種別です: 0x{payload[0]:X2}"),
        };
    }

    private static HeartbeatPingMessage DeserializeHeartbeatPing(ReadOnlySpan<byte> body)
    {
        EnsureExactLength(body, sizeof(long), MessageType.HeartbeatPing);
        var timestamp = BinaryPrimitives.ReadInt64BigEndian(body);
        return new HeartbeatPingMessage(timestamp);
    }

    private static HeartbeatPongMessage DeserializeHeartbeatPong(ReadOnlySpan<byte> body)
    {
        EnsureExactLength(body, sizeof(long), MessageType.HeartbeatPong);
        var timestamp = BinaryPrimitives.ReadInt64BigEndian(body);
        return new HeartbeatPongMessage(timestamp);
    }

    private static FocusEnterMessage DeserializeFocusEnter(ReadOnlySpan<byte> body)
    {
        var peerId = ReadPeerId(body, out var consumed);
        var remaining = body.Slice(consumed);
        EnsureExactLength(remaining, 1 + sizeof(double), MessageType.FocusEnter);

        var edge = ReadScreenEdge(remaining[0]);
        var normalizedPosition = ReadNormalizedPosition(remaining.Slice(1, sizeof(double)));
        return new FocusEnterMessage(peerId, edge, normalizedPosition);
    }

    private static FocusReturnMessage DeserializeFocusReturn(ReadOnlySpan<byte> body)
    {
        var peerId = ReadPeerId(body, out var consumed);
        var remaining = body.Slice(consumed);
        EnsureExactLength(remaining, 1 + sizeof(double), MessageType.FocusReturn);

        var edge = ReadScreenEdge(remaining[0]);
        var normalizedPosition = ReadNormalizedPosition(remaining.Slice(1, sizeof(double)));
        return new FocusReturnMessage(peerId, edge, normalizedPosition);
    }

    private static MouseMoveRelativeMessage DeserializeMouseMoveRelative(ReadOnlySpan<byte> body)
    {
        EnsureExactLength(body, sizeof(int) * 2, MessageType.MouseMoveRelative);
        var dx = BinaryPrimitives.ReadInt32BigEndian(body.Slice(0, sizeof(int)));
        var dy = BinaryPrimitives.ReadInt32BigEndian(body.Slice(sizeof(int), sizeof(int)));
        return new MouseMoveRelativeMessage(dx, dy);
    }

    private static MouseButtonMessage DeserializeMouseButton(ReadOnlySpan<byte> body)
    {
        EnsureExactLength(body, 2, MessageType.MouseButton);
        var button = ReadMouseButton(body[0]);
        var isDown = ReadBool(body[1], nameof(MouseButtonMessage.IsDown));
        return new MouseButtonMessage(button, isDown);
    }

    private static MouseWheelMessage DeserializeMouseWheel(ReadOnlySpan<byte> body)
    {
        EnsureExactLength(body, sizeof(int) * 2, MessageType.MouseWheel);
        var dx = BinaryPrimitives.ReadInt32BigEndian(body.Slice(0, sizeof(int)));
        var dy = BinaryPrimitives.ReadInt32BigEndian(body.Slice(sizeof(int), sizeof(int)));
        return new MouseWheelMessage(dx, dy);
    }

    private static KeyEventMessage DeserializeKeyEvent(ReadOnlySpan<byte> body)
    {
        EnsureExactLength(body, sizeof(ushort) * 3, MessageType.KeyEvent);
        var virtualKey = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(0, sizeof(ushort)));
        var scanCode = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(sizeof(ushort), sizeof(ushort)));
        var rawFlags = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(sizeof(ushort) * 2, sizeof(ushort)));
        if ((rawFlags & ~AllowedKeyFlagsMask) != 0)
        {
            throw new InvalidDataException($"不正な KeyFlags ビットが含まれています: 0x{rawFlags:X4}");
        }

        return new KeyEventMessage(virtualKey, scanCode, (KeyFlags)rawFlags);
    }

    private static ReleaseAllKeysMessage DeserializeReleaseAllKeys(ReadOnlySpan<byte> body)
    {
        EnsureExactLength(body, 0, MessageType.ReleaseAllKeys);
        return new ReleaseAllKeysMessage();
    }

    private static AudioGateMessage DeserializeAudioGate(ReadOnlySpan<byte> body)
    {
        var peerId = ReadPeerId(body, out var consumed);
        var remaining = body.Slice(consumed);
        EnsureExactLength(remaining, 1, MessageType.AudioGate);

        var isActive = ReadBool(remaining[0], nameof(AudioGateMessage.IsActive));
        return new AudioGateMessage(peerId, isActive);
    }

    private static int GetValidatedPeerIdByteCount(PeerId peerId)
    {
        if (!peerId.IsValid)
        {
            throw new ArgumentException("PeerId が空または空白です。", nameof(peerId));
        }

        var byteCount = StrictUtf8.GetByteCount(peerId.Value);
        if (byteCount is < 1 or > MaxPeerIdBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(peerId),
                $"PeerId の UTF-8 バイト長は 1〜{MaxPeerIdBytes} の範囲である必要があります。");
        }

        return byteCount;
    }

    private static int WritePeerId(PeerId peerId, Span<byte> destination)
    {
        var byteCount = GetValidatedPeerIdByteCount(peerId);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(0, sizeof(ushort)), (ushort)byteCount);
        var written = StrictUtf8.GetBytes(peerId.Value, destination.Slice(sizeof(ushort), byteCount));
        return sizeof(ushort) + written;
    }

    private static PeerId ReadPeerId(ReadOnlySpan<byte> source, out int bytesConsumed)
    {
        if (source.Length < sizeof(ushort))
        {
            throw new InvalidDataException("PeerId 長フィールドが途中で切れています。");
        }

        var byteCount = BinaryPrimitives.ReadUInt16BigEndian(source.Slice(0, sizeof(ushort)));
        if (byteCount is < 1 or > MaxPeerIdBytes)
        {
            throw new InvalidDataException($"PeerId 長が不正です: {byteCount}");
        }

        if (source.Length < sizeof(ushort) + byteCount)
        {
            throw new InvalidDataException("PeerId ペイロードが途中で切れています。");
        }

        string value;
        try
        {
            value = StrictUtf8.GetString(source.Slice(sizeof(ushort), byteCount));
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("PeerId が不正な UTF-8 バイト列です。", ex);
        }

        var peerId = new PeerId(value);
        if (!peerId.IsValid)
        {
            throw new InvalidDataException("PeerId が空白のみで構成されています。");
        }

        bytesConsumed = sizeof(ushort) + byteCount;
        return peerId;
    }

    private static void EnsureExactLength(ReadOnlySpan<byte> body, int expectedLength, MessageType messageType)
    {
        if (body.Length != expectedLength)
        {
            throw new InvalidDataException(
                $"{messageType} のペイロード長が不正です。期待={expectedLength}B, 実際={body.Length}B");
        }
    }

    private static ScreenEdge ReadScreenEdge(byte raw)
    {
        var edge = (ScreenEdge)raw;
        if (!Enum.IsDefined(edge))
        {
            throw new InvalidDataException($"不正な ScreenEdge 値です: {raw}");
        }

        return edge;
    }

    private static void ValidateScreenEdge(ScreenEdge edge)
    {
        if (!Enum.IsDefined(edge))
        {
            throw new ArgumentOutOfRangeException(nameof(edge), $"不正な ScreenEdge 値です: {edge}");
        }
    }

    private static double ReadNormalizedPosition(ReadOnlySpan<byte> source)
    {
        var value = BinaryPrimitives.ReadDoubleBigEndian(source);
        if (!double.IsFinite(value) || value < 0.0 || value > 1.0)
        {
            throw new InvalidDataException($"NormalizedPosition が [0.0, 1.0] の範囲外です: {value}");
        }

        return value;
    }

    private static void ValidateNormalizedPosition(double value)
    {
        if (!double.IsFinite(value) || value < 0.0 || value > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(value),
                $"NormalizedPosition は [0.0, 1.0] の有限値である必要があります: {value}");
        }
    }

    private static MouseButton ReadMouseButton(byte raw)
    {
        var button = (MouseButton)raw;
        if (!Enum.IsDefined(button))
        {
            throw new InvalidDataException($"不正な MouseButton 値です: {raw}");
        }

        return button;
    }

    private static void ValidateMouseButton(MouseButton button)
    {
        if (!Enum.IsDefined(button))
        {
            throw new ArgumentOutOfRangeException(nameof(button), $"不正な MouseButton 値です: {button}");
        }
    }

    private static void ValidateKeyFlags(KeyFlags flags)
    {
        if (((ushort)flags & ~AllowedKeyFlagsMask) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(flags), $"不正な KeyFlags 値です: {flags}");
        }
    }

    private static bool ReadBool(byte raw, string fieldName) => raw switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException($"{fieldName} のブール値が不正です: {raw}"),
    };
}
