using System.Security.Cryptography;
using System.Text;

namespace AgentWorkspace.Desktop.Services;

/// <summary>Encrypts secrets before they are written to the settings.</summary>
public interface ISecretProtector
{
    bool IsSupported { get; }
    string Protect(string plain);
    /// <summary>Null when the value cannot be decrypted, for example because another Windows user stored it.</summary>
    string? Unprotect(string stored);
}

/// <summary>Windows DPAPI in the scope of the current user, stored as base64.</summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    public bool IsSupported => OperatingSystem.IsWindows();

    public string Protect(string plain)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("API keys can only be stored on Windows.");
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
    }

    public string? Unprotect(string stored)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser)); }
        catch (Exception) { return null; }
    }
}
