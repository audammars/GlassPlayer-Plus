using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GlassPlayer;

/// <summary>Keeps sign-ins on disk, encrypted for your Windows user only. The Mac app has its own version (Keychain).</summary>
static class Secrets
{
    public static bool Exists(string store) => File.Exists(store);

    public static string? Load(string store)
        => Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(store), null, DataProtectionScope.CurrentUser));

    public static void Save(string store, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(store)!);
        File.WriteAllBytes(store, ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }

    public static void Delete(string store) { try { File.Delete(store); } catch { } }
}
