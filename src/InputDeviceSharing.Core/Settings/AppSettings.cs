using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Settings;

public enum AppRole
{
    Host = 0,
    Client = 1,
}

/// <summary>
/// 永続化されるアプリケーション設定。PSK は暗号化済み文字列（ProtectedPsk）としてのみ保持し平文保存しない。
/// </summary>
public sealed record AppSettings
{
    public AppRole Role { get; init; } = AppRole.Host;

    /// <summary>
    /// 共有機能の ON/OFF 状態。true の間は起動時・切断後・スリープ復帰後も自動で Listen / 接続を維持する。
    /// </summary>
    public bool SharingEnabled { get; init; } = true;

    public string RemoteHost { get; init; } = "127.0.0.1";
    public int Port { get; init; } = ProtocolConstants.DefaultPort;
    public string ProtectedPsk { get; init; } = string.Empty;

    public ScreenEdge ExitEdge { get; init; } = ScreenEdge.Right;
    public string SoftwareCursorMode { get; init; } = "Auto";

    public bool ClipboardSyncEnabled { get; init; } = true;
    public bool AudioSharingEnabled { get; init; } = true;
    public string? CaptureDeviceId { get; init; }
    public string? RenderDeviceId { get; init; }
    public AudioRoutingMode AudioRoutingMode { get; init; } = AudioRoutingMode.FollowCursor;

    public bool StartWithWindows { get; init; }
}
