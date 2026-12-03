namespace InputDeviceSharing.Core.Settings;

/// <summary>
/// PSK 等の秘密情報を OS 固有の保護機構（Windows DPAPI 等）で暗号化・復号する抽象。
/// </summary>
public interface ISecretProtector
{
    string Protect(string plaintext);
    string Unprotect(string protectedValue);
}
