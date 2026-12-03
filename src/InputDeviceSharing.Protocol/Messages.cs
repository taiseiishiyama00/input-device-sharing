namespace InputDeviceSharing.Protocol;

/// <summary>
/// 制御・入力チャネル（TCP + AES-256-GCM）で送受信するメッセージの基底型。
/// </summary>
public abstract record ProtocolMessage(MessageType Type);

public sealed record HeartbeatPingMessage(long TimestampUnixMs)
    : ProtocolMessage(MessageType.HeartbeatPing);

public sealed record HeartbeatPongMessage(long TimestampUnixMs)
    : ProtocolMessage(MessageType.HeartbeatPong);

/// <summary>
/// 親 PC から子 PC へフォーカスを渡す通知。
/// EntryEdge は子 PC 側でカーソルが出現する辺、NormalizedPosition はその辺上の比率 [0.0, 1.0]。
/// </summary>
public sealed record FocusEnterMessage(
    PeerId TargetPeerId,
    ScreenEdge EntryEdge,
    double NormalizedPosition)
    : ProtocolMessage(MessageType.FocusEnter);

/// <summary>
/// 子 PC から親 PC へフォーカスを戻す通知。
/// ExitEdge は子 PC 側でカーソルが抜けた辺、NormalizedPosition はその辺上の比率 [0.0, 1.0]。
/// </summary>
public sealed record FocusReturnMessage(
    PeerId SourcePeerId,
    ScreenEdge ExitEdge,
    double NormalizedPosition)
    : ProtocolMessage(MessageType.FocusReturn);

public sealed record MouseMoveRelativeMessage(int DeltaX, int DeltaY)
    : ProtocolMessage(MessageType.MouseMoveRelative);

public sealed record MouseButtonMessage(MouseButton Button, bool IsDown)
    : ProtocolMessage(MessageType.MouseButton);

public sealed record MouseWheelMessage(int DeltaX, int DeltaY)
    : ProtocolMessage(MessageType.MouseWheel);

public sealed record KeyEventMessage(ushort VirtualKey, ushort ScanCode, KeyFlags Flags)
    : ProtocolMessage(MessageType.KeyEvent);

public sealed record ReleaseAllKeysMessage()
    : ProtocolMessage(MessageType.ReleaseAllKeys);

public sealed record AudioGateMessage(PeerId TargetPeerId, bool IsActive)
    : ProtocolMessage(MessageType.AudioGate);
