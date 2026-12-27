using System.Security.Cryptography;
using System.Text;

namespace Indirici.App;

/// <summary>
/// Çerez gibi oturum bilgilerini Windows DPAPI ile şifreler: yalnız aynı Windows kullanıcısı çözebilir.
/// </summary>
public static class SecretProtector
{
    private static readonly byte[] Entropy = "Indirici.Headers.v1"u8.ToArray();

    public static string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    public static string Unprotect(string protectedText) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedText), Entropy, DataProtectionScope.CurrentUser));
}
