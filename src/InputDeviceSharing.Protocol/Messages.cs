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

/// <summary>
/// クリップボードでコピーされたファイルまたはディレクトリのメタデータ。
/// RelativePath は '/' 区切りの正規化相対パス（例: "report.pdf", "docs/sub/a.txt"）。
/// </summary>
public sealed record ClipboardFileEntryDescriptor(
    string RelativePath,
    long SizeBytes,
    bool IsDirectory);

/// <summary>
/// 単発のクリップボード更新メッセージ（UTF-8 テキストまたは PNG 画像）。
/// </summary>
public sealed record ClipboardUpdateMessage(
    ClipboardPayloadKind Kind,
    string Sha256Hex,
    ReadOnlyMemory<byte> Payload)
    : ProtocolMessage(MessageType.ClipboardUpdate);

/// <summary>
/// チャンク分割クリップボード転送（主にファイル・フォルダコピー）の開始通知。
/// </summary>
public sealed record ClipboardTransferStartMessage(
    Guid TransferId,
    ClipboardPayloadKind Kind,
    string OverallSha256Hex,
    long TotalBytes,
    IReadOnlyList<ClipboardFileEntryDescriptor> Entries)
    : ProtocolMessage(MessageType.ClipboardTransferStart);

/// <summary>
/// チャンク分割クリップボード転送の 1 チャンク（既定 64 KiB）。
/// </summary>
public sealed record ClipboardTransferChunkMessage(
    Guid TransferId,
    int EntryIndex,
    long Offset,
    ReadOnlyMemory<byte> Data)
    : ProtocolMessage(MessageType.ClipboardTransferChunk);

/// <summary>
/// チャンク分割クリップボード転送の完了通知。受信側で総バイト数と SHA-256 を検証して適用する。
/// </summary>
public sealed record ClipboardTransferCompleteMessage(
    Guid TransferId,
    string OverallSha256Hex)
    : ProtocolMessage(MessageType.ClipboardTransferComplete);

/// <summary>
/// 進行中のチャンク分割クリップボード転送の中断通知。
/// </summary>
public sealed record ClipboardTransferCancelMessage(
    Guid TransferId,
    string Reason)
    : ProtocolMessage(MessageType.ClipboardTransferCancel);
