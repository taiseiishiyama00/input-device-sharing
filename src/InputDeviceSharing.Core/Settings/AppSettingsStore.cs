using System.Text.Json;
using System.Text.Json.Serialization;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Settings;

/// <summary>
/// JSON ファイルへの設定永続化ストア。原子的書き込み（一時ファイル経由の置換）と PSK 保護を行う。
/// </summary>
public sealed class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _settingsFilePath;
    private readonly ISecretProtector _secretProtector;

    public AppSettingsStore(string settingsFilePath, ISecretProtector secretProtector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsFilePath);
        _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
        _settingsFilePath = settingsFilePath;
    }

    public static string DefaultSettingsFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "InputDeviceSharing",
        "config.json");

    public string SettingsFilePath => _settingsFilePath;

    public (AppSettings Settings, string PlaintextPsk) Load()
    {
        if (!File.Exists(_settingsFilePath))
        {
            return (new AppSettings(), string.Empty);
        }

        try
        {
            string json = File.ReadAllText(_settingsFilePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings = Normalize(settings);

            string psk = string.Empty;
            if (!string.IsNullOrWhiteSpace(settings.ProtectedPsk))
            {
                try
                {
                    psk = _secretProtector.Unprotect(settings.ProtectedPsk);
                }
                catch
                {
                    // 別ユーザー・破損時は空として安全にフォールバックする
                    psk = string.Empty;
                }
            }

            return (settings, psk);
        }
        catch
        {
            return (new AppSettings(), string.Empty);
        }
    }

    public AppSettings Save(AppSettings settings, string plaintextPsk)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string protectedPsk = string.IsNullOrEmpty(plaintextPsk)
            ? string.Empty
            : _secretProtector.Protect(plaintextPsk);

        var normalized = Normalize(settings) with { ProtectedPsk = protectedPsk };

        string? directory = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{_settingsFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(normalized, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _settingsFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                }
            }
        }

        return normalized;
    }

    private static AppSettings Normalize(AppSettings s) => s with
    {
        Port = s.Port is >= 1 and <= 65535 ? s.Port : ProtocolConstants.DefaultPort,
        RemoteHost = string.IsNullOrWhiteSpace(s.RemoteHost) ? "127.0.0.1" : s.RemoteHost.Trim(),
        SoftwareCursorMode = string.IsNullOrWhiteSpace(s.SoftwareCursorMode) ? "Auto" : s.SoftwareCursorMode,
    };
}
