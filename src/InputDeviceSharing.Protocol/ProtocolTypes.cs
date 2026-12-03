namespace InputDeviceSharing.Protocol;

/// <summary>
/// ネットワーク上のピア（PC）を一意に識別する ID。将来の 1→N 拡張に備え全層で共通利用する。
/// </summary>
public readonly record struct PeerId(string Value)
{
    public static PeerId Local { get; } = new("local");

    public bool IsValid => !string.IsNullOrWhiteSpace(Value);

    public override string ToString() => Value;
}

public enum MessageType : byte
{
    ClientHello = 0x01,
    ServerHello = 0x02,
    ClientAuth = 0x03,
    ServerAuth = 0x04,
    HeartbeatPing = 0x10,
    HeartbeatPong = 0x11,
    FocusEnter = 0x20,
    FocusReturn = 0x21,
    MouseMoveRelative = 0x30,
    MouseButton = 0x31,
    MouseWheel = 0x32,
    KeyEvent = 0x33,
    ReleaseAllKeys = 0x34,
    AudioGate = 0x40,
    ClipboardUpdate = 0x50,
    ClipboardTransferStart = 0x51,
    ClipboardTransferChunk = 0x52,
    ClipboardTransferComplete = 0x53,
    ClipboardTransferCancel = 0x54,
}

public enum ScreenEdge : byte
{
    Left = 0,
    Right = 1,
    Top = 2,
    Bottom = 3,
}

public enum MouseButton : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
    XButton1 = 3,
    XButton2 = 4,
}

[Flags]
public enum KeyFlags : ushort
{
    None = 0,
    Extended = 1 << 0,
    KeyUp = 1 << 1,
}

public enum MediaKind : byte
{
    Audio = 1,
    Video = 2,
}

public enum CodecId : byte
{
    PcmS16Le = 1,
    Opus = 2,
    H264 = 10,
    Mjpeg = 11,
}

public enum AudioRoutingMode : byte
{
    FollowCursor = 0,
    PinToHost = 1,
    PinToClient = 2,
}

public enum ClipboardPayloadKind : byte
{
    Text = 1,
    PngImage = 2,
    FileDropList = 3,
}

/// <summary>
/// UDP メディアストリーム共通ヘッダ。音声・将来のカメラ映像を統一エンベロープで扱う。
/// </summary>
public readonly record struct MediaFrameHeader(
    uint SessionId,
    byte StreamId,
    MediaKind MediaKind,
    CodecId CodecId,
    byte Flags,
    uint SequenceNumber,
    long TimestampMicroseconds);
