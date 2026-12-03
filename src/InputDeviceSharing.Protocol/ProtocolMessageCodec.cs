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
    public const int MaxSha256HexBytes = 128;
    public const int MaxClipboardEntries = 100_000;

    private const int GuidByteLength = 16;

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
            ClipboardUpdateMessage m => GetClipboardUpdateEncodedLength(m),
            ClipboardTransferStartMessage m => GetClipboardTransferStartEncodedLength(m),
            ClipboardTransferChunkMessage m => GetClipboardTransferChunkEncodedLength(m),
            ClipboardTransferCompleteMessage m => GetClipboardTransferCompleteEncodedLength(m),
            ClipboardTransferCancelMessage m => GetClipboardTransferCancelEncodedLength(m),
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

            case ClipboardUpdateMessage m:
                ValidateClipboardPayloadKind(m.Kind);
                ValidateClipboardPayloadLength(m.Payload.Length, nameof(ClipboardUpdateMessage.Payload));
                destination[offset++] = (byte)m.Kind;
                offset += WriteLengthPrefixedUtf8(
                    m.Sha256Hex,
                    minBytes: 0,
                    maxBytes: MaxSha256HexBytes,
                    paramName: nameof(ClipboardUpdateMessage.Sha256Hex),
                    destination.Slice(offset));
                BinaryPrimitives.WriteInt32BigEndian(destination.Slice(offset, sizeof(int)), m.Payload.Length);
                offset += sizeof(int);
                m.Payload.Span.CopyTo(destination.Slice(offset, m.Payload.Length));
                offset += m.Payload.Length;
                break;

            case ClipboardTransferStartMessage m:
                ValidateClipboardPayloadKind(m.Kind);
                ValidateNonNegativeInt64(m.TotalBytes, nameof(ClipboardTransferStartMessage.TotalBytes));
                ArgumentNullException.ThrowIfNull(m.Entries, nameof(ClipboardTransferStartMessage.Entries));
                ValidateClipboardEntryCount(m.Entries.Count);
                offset += WriteGuid(m.TransferId, destination.Slice(offset));
                destination[offset++] = (byte)m.Kind;
                offset += WriteLengthPrefixedUtf8(
                    m.OverallSha256Hex,
                    minBytes: 0,
                    maxBytes: MaxSha256HexBytes,
                    paramName: nameof(ClipboardTransferStartMessage.OverallSha256Hex),
                    destination.Slice(offset));
                BinaryPrimitives.WriteInt64BigEndian(destination.Slice(offset, sizeof(long)), m.TotalBytes);
                offset += sizeof(long);
                BinaryPrimitives.WriteInt32BigEndian(destination.Slice(offset, sizeof(int)), m.Entries.Count);
                offset += sizeof(int);
                for (var i = 0; i < m.Entries.Count; i++)
                {
                    var entry = m.Entries[i] ?? throw new ArgumentNullException(
                        nameof(ClipboardTransferStartMessage.Entries),
                        $"Entries[{i}] が null です。");
                    ValidateClipboardRelativePath(entry.RelativePath);
                    ValidateNonNegativeInt64(entry.SizeBytes, nameof(ClipboardFileEntryDescriptor.SizeBytes));
                    offset += WriteLengthPrefixedUtf8(
                        entry.RelativePath,
                        minBytes: 1,
                        maxBytes: ushort.MaxValue,
                        paramName: nameof(ClipboardFileEntryDescriptor.RelativePath),
                        destination.Slice(offset));
                    BinaryPrimitives.WriteInt64BigEndian(destination.Slice(offset, sizeof(long)), entry.SizeBytes);
                    offset += sizeof(long);
                    destination[offset++] = entry.IsDirectory ? (byte)1 : (byte)0;
                }

                break;

            case ClipboardTransferChunkMessage m:
                ValidateNonNegativeInt32(m.EntryIndex, nameof(ClipboardTransferChunkMessage.EntryIndex));
                ValidateNonNegativeInt64(m.Offset, nameof(ClipboardTransferChunkMessage.Offset));
                ValidateClipboardPayloadLength(m.Data.Length, nameof(ClipboardTransferChunkMessage.Data));
                offset += WriteGuid(m.TransferId, destination.Slice(offset));
                BinaryPrimitives.WriteInt32BigEndian(destination.Slice(offset, sizeof(int)), m.EntryIndex);
                offset += sizeof(int);
                BinaryPrimitives.WriteInt64BigEndian(destination.Slice(offset, sizeof(long)), m.Offset);
                offset += sizeof(long);
                BinaryPrimitives.WriteInt32BigEndian(destination.Slice(offset, sizeof(int)), m.Data.Length);
                offset += sizeof(int);
                m.Data.Span.CopyTo(destination.Slice(offset, m.Data.Length));
                offset += m.Data.Length;
                break;

            case ClipboardTransferCompleteMessage m:
                offset += WriteGuid(m.TransferId, destination.Slice(offset));
                offset += WriteLengthPrefixedUtf8(
                    m.OverallSha256Hex,
                    minBytes: 0,
                    maxBytes: MaxSha256HexBytes,
                    paramName: nameof(ClipboardTransferCompleteMessage.OverallSha256Hex),
                    destination.Slice(offset));
                break;

            case ClipboardTransferCancelMessage m:
                offset += WriteGuid(m.TransferId, destination.Slice(offset));
                offset += WriteLengthPrefixedUtf8(
                    m.Reason,
                    minBytes: 0,
                    maxBytes: ushort.MaxValue,
                    paramName: nameof(ClipboardTransferCancelMessage.Reason),
                    destination.Slice(offset));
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
            MessageType.ClipboardUpdate => DeserializeClipboardUpdate(body),
            MessageType.ClipboardTransferStart => DeserializeClipboardTransferStart(body),
            MessageType.ClipboardTransferChunk => DeserializeClipboardTransferChunk(body),
            MessageType.ClipboardTransferComplete => DeserializeClipboardTransferComplete(body),
            MessageType.ClipboardTransferCancel => DeserializeClipboardTransferCancel(body),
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

    private static ClipboardUpdateMessage DeserializeClipboardUpdate(ReadOnlySpan<byte> body)
    {
        if (body.Length < 1 + sizeof(ushort))
        {
            throw new InvalidDataException("ClipboardUpdate メッセージが途中で切れています。");
        }

        var kind = ReadClipboardPayloadKind(body[0]);
        var remaining = body.Slice(1);
        var sha256Hex = ReadLengthPrefixedUtf8(
            remaining,
            minBytes: 0,
            maxBytes: MaxSha256HexBytes,
            fieldName: nameof(ClipboardUpdateMessage.Sha256Hex),
            out var consumed);
        remaining = remaining.Slice(consumed);

        if (remaining.Length < sizeof(int))
        {
            throw new InvalidDataException("ClipboardUpdate の PayloadLen が途中で切れています。");
        }

        var payloadLength = BinaryPrimitives.ReadInt32BigEndian(remaining.Slice(0, sizeof(int)));
        if (payloadLength < 0 || payloadLength > ProtocolConstants.DefaultMaxClipboardBytes)
        {
            throw new InvalidDataException($"ClipboardUpdate の Payload 長が不正または上限超過です: {payloadLength}");
        }

        remaining = remaining.Slice(sizeof(int));
        EnsureExactLength(remaining, payloadLength, MessageType.ClipboardUpdate);

        var payload = payloadLength == 0
            ? ReadOnlyMemory<byte>.Empty
            : new ReadOnlyMemory<byte>(remaining.ToArray());
        return new ClipboardUpdateMessage(kind, sha256Hex, payload);
    }

    private static ClipboardTransferStartMessage DeserializeClipboardTransferStart(ReadOnlySpan<byte> body)
    {
        const int fixedPrefixLength = GuidByteLength + 1;
        if (body.Length < fixedPrefixLength)
        {
            throw new InvalidDataException("ClipboardTransferStart メッセージが途中で切れています。");
        }

        var transferId = ReadGuid(body.Slice(0, GuidByteLength));
        var kind = ReadClipboardPayloadKind(body[GuidByteLength]);
        var remaining = body.Slice(fixedPrefixLength);

        var overallSha256Hex = ReadLengthPrefixedUtf8(
            remaining,
            minBytes: 0,
            maxBytes: MaxSha256HexBytes,
            fieldName: nameof(ClipboardTransferStartMessage.OverallSha256Hex),
            out var consumed);
        remaining = remaining.Slice(consumed);

        if (remaining.Length < sizeof(long) + sizeof(int))
        {
            throw new InvalidDataException("ClipboardTransferStart のヘッダが途中で切れています。");
        }

        var totalBytes = BinaryPrimitives.ReadInt64BigEndian(remaining.Slice(0, sizeof(long)));
        if (totalBytes < 0)
        {
            throw new InvalidDataException($"ClipboardTransferStart の TotalBytes が負数です: {totalBytes}");
        }

        var entryCount = BinaryPrimitives.ReadInt32BigEndian(remaining.Slice(sizeof(long), sizeof(int)));
        if (entryCount < 0 || entryCount > MaxClipboardEntries)
        {
            throw new InvalidDataException($"ClipboardTransferStart の EntryCount が範囲外です: {entryCount}");
        }

        remaining = remaining.Slice(sizeof(long) + sizeof(int));

        const long minEntryBytes = sizeof(ushort) + 1 + sizeof(long) + 1;
        if ((long)entryCount * minEntryBytes > remaining.Length)
        {
            throw new InvalidDataException("ClipboardTransferStart のエントリ一覧が途中で切れています。");
        }

        var entries = entryCount == 0
            ? Array.Empty<ClipboardFileEntryDescriptor>()
            : new ClipboardFileEntryDescriptor[entryCount];

        for (var i = 0; i < entryCount; i++)
        {
            var relativePath = ReadLengthPrefixedUtf8(
                remaining,
                minBytes: 1,
                maxBytes: ushort.MaxValue,
                fieldName: nameof(ClipboardFileEntryDescriptor.RelativePath),
                out var pathConsumed);
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                throw new InvalidDataException("ClipboardFileEntryDescriptor の RelativePath が空白のみで構成されています。");
            }

            remaining = remaining.Slice(pathConsumed);
            if (remaining.Length < sizeof(long) + 1)
            {
                throw new InvalidDataException("ClipboardFileEntryDescriptor のメタデータが途中で切れています。");
            }

            var sizeBytes = BinaryPrimitives.ReadInt64BigEndian(remaining.Slice(0, sizeof(long)));
            if (sizeBytes < 0)
            {
                throw new InvalidDataException($"ClipboardFileEntryDescriptor の SizeBytes が負数です: {sizeBytes}");
            }

            var isDirectory = ReadBool(remaining[sizeof(long)], nameof(ClipboardFileEntryDescriptor.IsDirectory));
            remaining = remaining.Slice(sizeof(long) + 1);

            entries[i] = new ClipboardFileEntryDescriptor(relativePath, sizeBytes, isDirectory);
        }

        if (!remaining.IsEmpty)
        {
            throw new InvalidDataException(
                $"{MessageType.ClipboardTransferStart} に余剰バイトが含まれています。余剰={remaining.Length}B");
        }

        return new ClipboardTransferStartMessage(transferId, kind, overallSha256Hex, totalBytes, entries);
    }

    private static ClipboardTransferChunkMessage DeserializeClipboardTransferChunk(ReadOnlySpan<byte> body)
    {
        const int headerLength = GuidByteLength + sizeof(int) + sizeof(long) + sizeof(int);
        if (body.Length < headerLength)
        {
            throw new InvalidDataException("ClipboardTransferChunk のヘッダが途中で切れています。");
        }

        var offset = 0;
        var transferId = ReadGuid(body.Slice(offset, GuidByteLength));
        offset += GuidByteLength;

        var entryIndex = BinaryPrimitives.ReadInt32BigEndian(body.Slice(offset, sizeof(int)));
        offset += sizeof(int);
        if (entryIndex < 0)
        {
            throw new InvalidDataException($"ClipboardTransferChunk の EntryIndex が負数です: {entryIndex}");
        }

        var chunkOffset = BinaryPrimitives.ReadInt64BigEndian(body.Slice(offset, sizeof(long)));
        offset += sizeof(long);
        if (chunkOffset < 0)
        {
            throw new InvalidDataException($"ClipboardTransferChunk の Offset が負数です: {chunkOffset}");
        }

        var dataLength = BinaryPrimitives.ReadInt32BigEndian(body.Slice(offset, sizeof(int)));
        offset += sizeof(int);
        if (dataLength < 0 || dataLength > ProtocolConstants.DefaultMaxClipboardBytes)
        {
            throw new InvalidDataException($"ClipboardTransferChunk の Data 長が不正または上限超過です: {dataLength}");
        }

        var remaining = body.Slice(offset);
        EnsureExactLength(remaining, dataLength, MessageType.ClipboardTransferChunk);

        var data = dataLength == 0
            ? ReadOnlyMemory<byte>.Empty
            : new ReadOnlyMemory<byte>(remaining.ToArray());
        return new ClipboardTransferChunkMessage(transferId, entryIndex, chunkOffset, data);
    }

    private static ClipboardTransferCompleteMessage DeserializeClipboardTransferComplete(ReadOnlySpan<byte> body)
    {
        if (body.Length < GuidByteLength)
        {
            throw new InvalidDataException("ClipboardTransferComplete メッセージが途中で切れています。");
        }

        var transferId = ReadGuid(body.Slice(0, GuidByteLength));
        var remaining = body.Slice(GuidByteLength);
        var overallSha256Hex = ReadLengthPrefixedUtf8(
            remaining,
            minBytes: 0,
            maxBytes: MaxSha256HexBytes,
            fieldName: nameof(ClipboardTransferCompleteMessage.OverallSha256Hex),
            out var consumed);
        remaining = remaining.Slice(consumed);

        if (!remaining.IsEmpty)
        {
            throw new InvalidDataException(
                $"{MessageType.ClipboardTransferComplete} に余剰バイトが含まれています。余剰={remaining.Length}B");
        }

        return new ClipboardTransferCompleteMessage(transferId, overallSha256Hex);
    }

    private static ClipboardTransferCancelMessage DeserializeClipboardTransferCancel(ReadOnlySpan<byte> body)
    {
        if (body.Length < GuidByteLength)
        {
            throw new InvalidDataException("ClipboardTransferCancel メッセージが途中で切れています。");
        }

        var transferId = ReadGuid(body.Slice(0, GuidByteLength));
        var remaining = body.Slice(GuidByteLength);
        var reason = ReadLengthPrefixedUtf8(
            remaining,
            minBytes: 0,
            maxBytes: ushort.MaxValue,
            fieldName: nameof(ClipboardTransferCancelMessage.Reason),
            out var consumed);
        remaining = remaining.Slice(consumed);

        if (!remaining.IsEmpty)
        {
            throw new InvalidDataException(
                $"{MessageType.ClipboardTransferCancel} に余剰バイトが含まれています。余剰={remaining.Length}B");
        }

        return new ClipboardTransferCancelMessage(transferId, reason);
    }

    private static int GetClipboardUpdateEncodedLength(ClipboardUpdateMessage message)
    {
        ValidateClipboardPayloadKind(message.Kind);
        var sha256Bytes = GetValidatedUtf8ByteCount(
            message.Sha256Hex,
            minBytes: 0,
            maxBytes: MaxSha256HexBytes,
            paramName: nameof(ClipboardUpdateMessage.Sha256Hex));
        ValidateClipboardPayloadLength(message.Payload.Length, nameof(ClipboardUpdateMessage.Payload));

        return 1 + 1 + sizeof(ushort) + sha256Bytes + sizeof(int) + message.Payload.Length;
    }

    private static int GetClipboardTransferStartEncodedLength(ClipboardTransferStartMessage message)
    {
        ValidateClipboardPayloadKind(message.Kind);
        ValidateNonNegativeInt64(message.TotalBytes, nameof(ClipboardTransferStartMessage.TotalBytes));
        ArgumentNullException.ThrowIfNull(message.Entries, nameof(ClipboardTransferStartMessage.Entries));
        ValidateClipboardEntryCount(message.Entries.Count);

        var sha256Bytes = GetValidatedUtf8ByteCount(
            message.OverallSha256Hex,
            minBytes: 0,
            maxBytes: MaxSha256HexBytes,
            paramName: nameof(ClipboardTransferStartMessage.OverallSha256Hex));

        long totalLength = 1L + GuidByteLength + 1 + sizeof(ushort) + sha256Bytes + sizeof(long) + sizeof(int);
        for (var i = 0; i < message.Entries.Count; i++)
        {
            var entry = message.Entries[i] ?? throw new ArgumentNullException(
                nameof(ClipboardTransferStartMessage.Entries),
                $"Entries[{i}] が null です。");
            ValidateClipboardRelativePath(entry.RelativePath);
            ValidateNonNegativeInt64(entry.SizeBytes, nameof(ClipboardFileEntryDescriptor.SizeBytes));

            var pathBytes = GetValidatedUtf8ByteCount(
                entry.RelativePath,
                minBytes: 1,
                maxBytes: ushort.MaxValue,
                paramName: nameof(ClipboardFileEntryDescriptor.RelativePath));
            totalLength += sizeof(ushort) + pathBytes + sizeof(long) + 1;
            if (totalLength > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(ClipboardTransferStartMessage.Entries),
                    "ClipboardTransferStart メッセージの総バイト長が上限を超えました。");
            }
        }

        return (int)totalLength;
    }

    private static int GetClipboardTransferChunkEncodedLength(ClipboardTransferChunkMessage message)
    {
        ValidateNonNegativeInt32(message.EntryIndex, nameof(ClipboardTransferChunkMessage.EntryIndex));
        ValidateNonNegativeInt64(message.Offset, nameof(ClipboardTransferChunkMessage.Offset));
        ValidateClipboardPayloadLength(message.Data.Length, nameof(ClipboardTransferChunkMessage.Data));

        return 1 + GuidByteLength + sizeof(int) + sizeof(long) + sizeof(int) + message.Data.Length;
    }

    private static int GetClipboardTransferCompleteEncodedLength(ClipboardTransferCompleteMessage message)
    {
        var sha256Bytes = GetValidatedUtf8ByteCount(
            message.OverallSha256Hex,
            minBytes: 0,
            maxBytes: MaxSha256HexBytes,
            paramName: nameof(ClipboardTransferCompleteMessage.OverallSha256Hex));

        return 1 + GuidByteLength + sizeof(ushort) + sha256Bytes;
    }

    private static int GetClipboardTransferCancelEncodedLength(ClipboardTransferCancelMessage message)
    {
        var reasonBytes = GetValidatedUtf8ByteCount(
            message.Reason,
            minBytes: 0,
            maxBytes: ushort.MaxValue,
            paramName: nameof(ClipboardTransferCancelMessage.Reason));

        return 1 + GuidByteLength + sizeof(ushort) + reasonBytes;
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

    private static int WriteGuid(Guid value, Span<byte> destination)
    {
        if (!value.TryWriteBytes(destination.Slice(0, GuidByteLength), bigEndian: true, out var written) ||
            written != GuidByteLength)
        {
            throw new InvalidOperationException("Guid のシリアライズに失敗しました。");
        }

        return GuidByteLength;
    }

    private static Guid ReadGuid(ReadOnlySpan<byte> source)
    {
        return new Guid(source.Slice(0, GuidByteLength), bigEndian: true);
    }

    private static int GetValidatedUtf8ByteCount(string value, int minBytes, int maxBytes, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);

        var byteCount = StrictUtf8.GetByteCount(value);
        if (byteCount < minBytes || byteCount > maxBytes)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                $"{paramName} の UTF-8 バイト長は {minBytes}〜{maxBytes} の範囲である必要があります。");
        }

        return byteCount;
    }

    private static int WriteLengthPrefixedUtf8(
        string value,
        int minBytes,
        int maxBytes,
        string paramName,
        Span<byte> destination)
    {
        var byteCount = GetValidatedUtf8ByteCount(value, minBytes, maxBytes, paramName);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(0, sizeof(ushort)), (ushort)byteCount);
        var written = byteCount == 0
            ? 0
            : StrictUtf8.GetBytes(value, destination.Slice(sizeof(ushort), byteCount));
        return sizeof(ushort) + written;
    }

    private static string ReadLengthPrefixedUtf8(
        ReadOnlySpan<byte> source,
        int minBytes,
        int maxBytes,
        string fieldName,
        out int bytesConsumed)
    {
        if (source.Length < sizeof(ushort))
        {
            throw new InvalidDataException($"{fieldName} 長フィールドが途中で切れています。");
        }

        var byteCount = BinaryPrimitives.ReadUInt16BigEndian(source.Slice(0, sizeof(ushort)));
        if (byteCount < minBytes || byteCount > maxBytes)
        {
            throw new InvalidDataException($"{fieldName} 長が不正です: {byteCount}");
        }

        if (source.Length < sizeof(ushort) + byteCount)
        {
            throw new InvalidDataException($"{fieldName} ペイロードが途中で切れています。");
        }

        string value;
        if (byteCount == 0)
        {
            value = string.Empty;
        }
        else
        {
            try
            {
                value = StrictUtf8.GetString(source.Slice(sizeof(ushort), byteCount));
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException($"{fieldName} が不正な UTF-8 バイト列です。", ex);
            }
        }

        bytesConsumed = sizeof(ushort) + byteCount;
        return value;
    }

    private static ClipboardPayloadKind ReadClipboardPayloadKind(byte raw)
    {
        var kind = (ClipboardPayloadKind)raw;
        if (!Enum.IsDefined(kind))
        {
            throw new InvalidDataException($"不正な ClipboardPayloadKind 値です: {raw}");
        }

        return kind;
    }

    private static void ValidateClipboardPayloadKind(ClipboardPayloadKind kind)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), $"不正な ClipboardPayloadKind 値です: {kind}");
        }
    }

    private static void ValidateClipboardPayloadLength(int length, string paramName)
    {
        if (length < 0 || length > ProtocolConstants.DefaultMaxClipboardBytes)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                $"{paramName} の長さは 0〜{ProtocolConstants.DefaultMaxClipboardBytes} の範囲である必要があります: {length}");
        }
    }

    private static void ValidateClipboardEntryCount(int count)
    {
        if (count < 0 || count > MaxClipboardEntries)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ClipboardTransferStartMessage.Entries),
                $"Entries の要素数は 0〜{MaxClipboardEntries} の範囲である必要があります: {count}");
        }
    }

    private static void ValidateClipboardRelativePath(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath, nameof(ClipboardFileEntryDescriptor.RelativePath));
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("RelativePath が空または空白です。", nameof(ClipboardFileEntryDescriptor.RelativePath));
        }
    }

    private static void ValidateNonNegativeInt32(int value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, $"{paramName} は 0 以上である必要があります: {value}");
        }
    }

    private static void ValidateNonNegativeInt64(long value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, $"{paramName} は 0 以上である必要があります: {value}");
        }
    }
}
