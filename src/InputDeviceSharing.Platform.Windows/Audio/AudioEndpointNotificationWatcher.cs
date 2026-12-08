using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace InputDeviceSharing.Platform.Windows.Audio;

/// <summary>
/// Windows Core Audio のエンドポイント状態変化・既定デバイス切替を監視し、
/// 関連する変更のみをノンブロッキングに通知する軽量ウォッチャー。
/// </summary>
internal sealed class AudioEndpointNotificationWatcher : IMMNotificationClient, IDisposable
{
    private readonly DataFlow _targetFlow;
    private readonly Func<string?> _getTargetDeviceId;
    private readonly Func<string?> _getActiveDeviceId;
    private readonly Action<string> _onRelevantChange;
    private readonly MMDeviceEnumerator? _enumerator;
    private int _disposed;

    public AudioEndpointNotificationWatcher(
        DataFlow targetFlow,
        Func<string?> getTargetDeviceId,
        Func<string?> getActiveDeviceId,
        Action<string> onRelevantChange)
    {
        _targetFlow = targetFlow;
        _getTargetDeviceId = getTargetDeviceId ?? throw new ArgumentNullException(nameof(getTargetDeviceId));
        _getActiveDeviceId = getActiveDeviceId ?? throw new ArgumentNullException(nameof(getActiveDeviceId));
        _onRelevantChange = onRelevantChange ?? throw new ArgumentNullException(nameof(onRelevantChange));

        try
        {
            _enumerator = new MMDeviceEnumerator();
            _enumerator.RegisterEndpointNotificationCallback(this);
        }
        catch
        {
            _enumerator?.Dispose();
            _enumerator = null;
        }
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (Volatile.Read(ref _disposed) != 0 || flow != _targetFlow || role != Role.Multimedia)
        {
            return;
        }

        try
        {
            // 自動（既定デバイス追従）モードのときのみ既定デバイス切替に追従する
            string? requestedId = _getTargetDeviceId();
            if (!string.IsNullOrWhiteSpace(requestedId))
            {
                return;
            }

            string? activeId = _getActiveDeviceId();
            if (!string.Equals(activeId, defaultDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                _onRelevantChange("既定オーディオデバイス変更");
            }
        }
        catch
        {
            // COM コールバックからマネージド例外を漏らすと Audio サービス通知スレッドが不安定になるため抑止する
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            if (IsRelevantDevice(deviceId))
            {
                _onRelevantChange($"デバイス状態変化 ({newState})");
            }
        }
        catch
        {
        }
    }

    public void OnDeviceAdded(string pwstrDeviceId)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            if (IsRelevantDevice(pwstrDeviceId) || string.IsNullOrWhiteSpace(_getActiveDeviceId()))
            {
                _onRelevantChange("オーディオデバイス追加");
            }
        }
        catch
        {
        }
    }

    public void OnDeviceRemoved(string deviceId)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            if (IsRelevantDevice(deviceId))
            {
                _onRelevantChange("オーディオデバイス削除");
            }
        }
        catch
        {
        }
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
        // 音量・アイコン等の頻繁なプロパティ変更では不要な再初期化を行わない
    }

    private bool IsRelevantDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        string? requestedId = _getTargetDeviceId();
        if (!string.IsNullOrWhiteSpace(requestedId) &&
            string.Equals(requestedId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? activeId = _getActiveDeviceId();
        return !string.IsNullOrWhiteSpace(activeId) &&
               string.Equals(activeId, deviceId, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_enumerator is not null)
        {
            try
            {
                _enumerator.UnregisterEndpointNotificationCallback(this);
            }
            catch
            {
            }

            try
            {
                _enumerator.Dispose();
            }
            catch
            {
            }
        }
    }
}
