namespace InputDeviceSharing.Platform.Windows.Audio;

/// <summary>
/// Windows WASAPI オーディオエンドポイントの概要情報。
/// </summary>
public sealed record AudioDeviceInfo(
    string DeviceId,
    string FriendlyName,
    bool IsDefault,
    bool IsLikelyVirtualCable);
