using System.Text;
using InputDeviceSharing.Core.Settings;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Tests;

public sealed class AppSettingsStoreTests : IDisposable
{
    private readonly string _tempDir;

    public AppSettingsStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ids-settings-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void SaveAndLoad_RoundtripsSettingsAndDoesNotPersistPlaintextPsk()
    {
        string path = Path.Combine(_tempDir, "config.json");
        var store = new AppSettingsStore(path, new FakeSecretProtector());
        const string secretPsk = "super-secret-lan-psk-2026!";

        var original = new AppSettings
        {
            Role = AppRole.Client,
            SharingEnabled = true,
            RemoteHost = "192.168.10.25",
            Port = 25000,
            ExitEdge = ScreenEdge.Left,
            SoftwareCursorMode = "AlwaysOn",
            ClipboardSyncEnabled = false,
            AudioSharingEnabled = true,
            CaptureDeviceId = "mic-1",
            RenderDeviceId = "cable-1",
            AudioRoutingMode = AudioRoutingMode.PinToClient,
            StartWithWindows = true,
        };

        store.Save(original, secretPsk);

        string rawJson = File.ReadAllText(path);
        Assert.DoesNotContain(secretPsk, rawJson);

        var (loaded, loadedPsk) = store.Load();
        Assert.Equal(secretPsk, loadedPsk);
        Assert.Equal(AppRole.Client, loaded.Role);
        Assert.True(loaded.SharingEnabled);
        Assert.Equal("192.168.10.25", loaded.RemoteHost);
        Assert.Equal(25000, loaded.Port);
        Assert.Equal(ScreenEdge.Left, loaded.ExitEdge);
        Assert.Equal("AlwaysOn", loaded.SoftwareCursorMode);
        Assert.False(loaded.ClipboardSyncEnabled);
        Assert.True(loaded.AudioSharingEnabled);
        Assert.Equal("mic-1", loaded.CaptureDeviceId);
        Assert.Equal("cable-1", loaded.RenderDeviceId);
        Assert.Equal(AudioRoutingMode.PinToClient, loaded.AudioRoutingMode);
        Assert.True(loaded.StartWithWindows);
    }

    [Fact]
    public void Load_CorruptedFileOrUndecryptablePsk_FallsBackSafely()
    {
        string path = Path.Combine(_tempDir, "broken.json");
        File.WriteAllText(path, "{ broken json");

        var store = new AppSettingsStore(path, new FakeSecretProtector());
        var (settings, psk) = store.Load();

        Assert.Equal(ProtocolConstants.DefaultPort, settings.Port);
        Assert.Equal(string.Empty, psk);
    }

    private sealed class FakeSecretProtector : ISecretProtector
    {
        public string Protect(string plaintext)
            => "ENC:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

        public string Unprotect(string protectedValue)
        {
            if (!protectedValue.StartsWith("ENC:", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Invalid token");
            }

            return Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue[4..]));
        }
    }
}
