using System.Runtime.InteropServices;
using System.Text;

namespace Lightspeed.Core;

/// <summary>Secrets in the user's login keychain, the macOS counterpart
/// of what Windows keeps for a user with DPAPI: the rclone config
/// password. An item is a generic
/// password named by a service and an account, readable by this user
/// alone, and by the program that wrote it without asking; another
/// program reading it makes macOS ask the user first. macOS-only;
/// callers check the platform.</summary>
public static class MacKeychain
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const int NotFound = -25300; // errSecItemNotFound

    /// <summary>The item's bytes, or null when there is none.</summary>
    public static unsafe byte[]? Find(string service, string account)
    {
        var s = Encoding.UTF8.GetBytes(service);
        var a = Encoding.UTF8.GetBytes(account);
        uint length;
        void* data;
        int status;
        fixed (byte* sp = s, ap = a)
            status = SecKeychainFindGenericPassword(0, (uint)s.Length, sp, (uint)a.Length, ap, &length, &data, null);
        if (status == NotFound)
            return null;
        if (status != 0)
            throw new IOException($"the keychain refused to read {service} (error {status})");
        try
        {
            return new ReadOnlySpan<byte>(data, (int)length).ToArray();
        }
        finally
        {
            SecKeychainItemFreeContent(0, data);
        }
    }

    /// <summary>Keep bytes under a service and an account that hold
    /// nothing yet.</summary>
    public static unsafe void Add(string service, string account, byte[] secret)
    {
        var s = Encoding.UTF8.GetBytes(service);
        var a = Encoding.UTF8.GetBytes(account);
        int status;
        fixed (byte* sp = s, ap = a, pp = secret)
            status = SecKeychainAddGenericPassword(
                0, (uint)s.Length, sp, (uint)a.Length, ap, (uint)secret.Length, pp, null);
        if (status != 0)
            throw new IOException($"the keychain refused to keep {service} (error {status})");
    }

    [DllImport(Security)]
    private static extern unsafe int SecKeychainFindGenericPassword(
        nint keychain, uint serviceLength, byte* service, uint accountLength, byte* account,
        uint* passwordLength, void** passwordData, nint* item);

    [DllImport(Security)]
    private static extern unsafe int SecKeychainAddGenericPassword(
        nint keychain, uint serviceLength, byte* service, uint accountLength, byte* account,
        uint passwordLength, void* passwordData, nint* item);

    [DllImport(Security)]
    private static extern unsafe int SecKeychainItemFreeContent(nint attributes, void* data);
}
