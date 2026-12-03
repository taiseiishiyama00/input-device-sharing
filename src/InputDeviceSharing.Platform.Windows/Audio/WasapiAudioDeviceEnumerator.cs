using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace InputDeviceSharing.Platform.Windows.Audio;

/// <summary>
/// WASAPI オーディオデバイス（キャプチャ／レンダー）の列挙と仮想ケーブル判定を提供する。
/// </summary>
public static class WasapiAudioDeviceEnumerator
{
    private static readonly string[] VirtualCableKeywords =
    [
        "CABLE Input",
        "VB-Audio",
        "Virtual Audio",
        "VoiceMeeter Input",
    ];

    /// <summary>
    /// アクティブなキャプチャ（マイク入力）エンドポイント一覧を取得する。
    /// </summary>
    public static IReadOnlyList<AudioDeviceInfo> GetCaptureDevices()
    {
        return EnumerateDevices(DataFlow.Capture);
    }

    /// <summary>
    /// アクティブなレンダー（出力）エンドポイント一覧を取得する。
    /// </summary>
    public static IReadOnlyList<AudioDeviceInfo> GetRenderDevices()
    {
        return EnumerateDevices(DataFlow.Render);
    }

    /// <summary>
    /// デバイス表示名が VB-Cable (CABLE Input / VB-Audio) であるかを厳密に判定する。
    /// </summary>
    public static bool IsVbCableDeviceName(string friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            return false;
        }

        return friendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// デバイス表示名から VB-Cable / VoiceMeeter 等の仮想オーディオデバイスらしさを判定する。
    /// </summary>
    public static bool IsVirtualCableDeviceName(string friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            return false;
        }

        foreach (string keyword in VirtualCableKeywords)
        {
            if (friendlyName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<AudioDeviceInfo> EnumerateDevices(DataFlow dataFlow)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultDeviceId = TryGetDefaultDeviceId(enumerator, dataFlow);

            MMDeviceCollection endpoints = enumerator.EnumerateAudioEndPoints(dataFlow, DeviceState.Active);
            var devices = new List<AudioDeviceInfo>(endpoints.Count);

            foreach (MMDevice endpoint in endpoints)
            {
                using (endpoint)
                {
                    try
                    {
                        string id = endpoint.ID;
                        string friendlyName = endpoint.FriendlyName;
                        bool isDefault = defaultDeviceId is not null
                            && string.Equals(id, defaultDeviceId, StringComparison.OrdinalIgnoreCase);
                        bool isVirtualCable = IsVirtualCableDeviceName(friendlyName);

                        devices.Add(new AudioDeviceInfo(id, friendlyName, isDefault, isVirtualCable));
                    }
                    catch (COMException)
                    {
                        // 個別デバイスのプロパティ取得失敗はスキップし、他デバイスの列挙を継続する。
                    }
                }
            }

            return devices;
        }
        catch (COMException)
        {
            return Array.Empty<AudioDeviceInfo>();
        }
    }

    private static string? TryGetDefaultDeviceId(MMDeviceEnumerator enumerator, DataFlow dataFlow)
    {
        try
        {
            using MMDevice defaultDevice = enumerator.GetDefaultAudioEndpoint(dataFlow, Role.Multimedia);
            return defaultDevice.ID;
        }
        catch (COMException)
        {
            return null;
        }
    }
}
