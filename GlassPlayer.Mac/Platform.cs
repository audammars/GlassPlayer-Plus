using System.Runtime.InteropServices;
using System.Text;

namespace GlassPlayer;

/// <summary>Keeps sign-ins in your Mac's Keychain. (Run on another system while developing, they last until you quit.)</summary>
static class Secrets
{
    const string Security = "/System/Library/Frameworks/Security.framework/Security";
    const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [DllImport(Security)] static extern int SecKeychainAddGenericPassword(IntPtr keychain, int serviceLen, byte[] service, int accountLen, byte[] account, int passwordLen, byte[] password, IntPtr item);
    [DllImport(Security)] static extern int SecKeychainFindGenericPassword(IntPtr keychain, int serviceLen, byte[] service, int accountLen, byte[] account, out int passwordLen, out IntPtr password, out IntPtr item);
    [DllImport(Security, EntryPoint = "SecKeychainFindGenericPassword")] static extern int FindItem(IntPtr keychain, int serviceLen, byte[] service, int accountLen, byte[] account, IntPtr noLen, IntPtr noPassword, out IntPtr item);
    [DllImport(Security)] static extern int SecKeychainItemFreeContent(IntPtr attrs, IntPtr data);
    [DllImport(Security)] static extern int SecKeychainItemDelete(IntPtr item);
    [DllImport(Security)] static extern int SecKeychainItemModifyContent(IntPtr item, IntPtr attrs, int length, byte[] data);
    [DllImport(CoreFoundation)] static extern void CFRelease(IntPtr obj);

    static readonly byte[] Service = "GlassPlayer+"u8.ToArray();
    static readonly Dictionary<string, string> Memory = new();
    static byte[] Account(string store) => Encoding.UTF8.GetBytes(Path.GetFileNameWithoutExtension(store));

    static bool Find(string store, out IntPtr item)
    {
        var a = Account(store);
        return FindItem(IntPtr.Zero, Service.Length, Service, a.Length, a, IntPtr.Zero, IntPtr.Zero, out item) == 0;
    }

    public static bool Exists(string store)
    {
        if (Memory.ContainsKey(store)) return true;
        if (!OperatingSystem.IsMacOS() || !Find(store, out var item)) return false;
        CFRelease(item);
        return true;
    }

    public static string? Load(string store)
    {
        if (Memory.TryGetValue(store, out var known)) return known;
        if (!OperatingSystem.IsMacOS()) return null;
        var a = Account(store);
        if (SecKeychainFindGenericPassword(IntPtr.Zero, Service.Length, Service, a.Length, a, out int len, out var data, out var item) != 0) return null;
        var bytes = new byte[len];
        Marshal.Copy(data, bytes, 0, len);
        SecKeychainItemFreeContent(IntPtr.Zero, data);
        CFRelease(item);
        return Memory[store] = Encoding.UTF8.GetString(bytes);
    }

    public static void Save(string store, string value)
    {
        Memory[store] = value;
        if (!OperatingSystem.IsMacOS()) return;
        var bytes = Encoding.UTF8.GetBytes(value);
        int error;
        if (Find(store, out var item)) { error = SecKeychainItemModifyContent(item, IntPtr.Zero, bytes.Length, bytes); CFRelease(item); }
        else
        {
            var a = Account(store);
            error = SecKeychainAddGenericPassword(IntPtr.Zero, Service.Length, Service, a.Length, a, bytes.Length, bytes, IntPtr.Zero);
        }
        // Still signed in for this session; just not remembered next time.
        if (error != 0) AudioEngine.Log($"Keychain couldn't save a sign-in (error {error})");
    }

    public static void Delete(string store)
    {
        Memory.Remove(store);
        if (OperatingSystem.IsMacOS() && Find(store, out var item)) { SecKeychainItemDelete(item); CFRelease(item); }
    }

    /// <summary>For the self-test: forget the in-memory copy so the next Load really reads the Keychain.</summary>
    internal static void ForgetMemory() => Memory.Clear();
}

/// <summary>
/// The Windows app plays Spotify inside itself through Edge's browser engine. That isn't
/// available on a Mac, so this stays unused and Premium songs play through the Spotify app.
/// </summary>
class WebPlayer
{
    public bool AccountError => false;
    public Task StartAsync() => Task.CompletedTask;
    public Task<string?> WaitReadyAsync(TimeSpan timeout) => Task.FromResult<string?>(null);
    public Task CallAsync(string js) => Task.CompletedTask;
    public void ClearState() { }
    public (bool Playing, int Progress, int Duration, string? Uri)? Current() => null;
}
