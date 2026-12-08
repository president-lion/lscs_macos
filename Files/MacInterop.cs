using System.Runtime.InteropServices;

namespace Lightspeed.Files;

/// <summary>Hand-written P/Invoke over the slices of CoreFoundation,
/// Launch Services and the Objective-C runtime the macOS file opener
/// uses (<see cref="MacFileOpener"/>, <see cref="ShellFileOps"/>):
/// strings, arrays and URLs, the applications that open a kind of file
/// and its name, and the Trash. macOS-only; callers check the platform.
/// A CFString is an NSString (toll-free bridging), so the strings made
/// here are passed to Objective-C as they are.</summary>
internal static class MacInterop
{
    private const string CoreFoundation =
        "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreServices =
        "/System/Library/Frameworks/CoreServices.framework/CoreServices";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    private const int PosixPathStyle = 0; // kCFURLPOSIXPathStyle
    private const uint AllRoles = 0xFFFFFFFF; // kLSRolesAll

    [StructLayout(LayoutKind.Sequential)]
    private struct CFRange
    {
        public nint Location;
        public nint Length;
    }

    [DllImport(CoreFoundation)]
    private static extern unsafe nint CFStringCreateWithCharacters(nint allocator, char* chars, nint length);

    [DllImport(CoreFoundation)]
    private static extern nint CFStringGetLength(nint text);

    [DllImport(CoreFoundation)]
    private static extern unsafe void CFStringGetCharacters(nint text, CFRange range, char* buffer);

    [DllImport(CoreFoundation)]
    public static extern void CFRelease(nint obj);

    [DllImport(CoreFoundation)]
    private static extern nint CFArrayGetCount(nint array);

    [DllImport(CoreFoundation)]
    private static extern nint CFArrayGetValueAtIndex(nint array, nint index);

    [DllImport(CoreFoundation)]
    private static extern nint CFURLCreateWithFileSystemPath(
        nint allocator, nint path, int style, [MarshalAs(UnmanagedType.I1)] bool isDirectory);

    [DllImport(CoreFoundation)]
    private static extern nint CFURLCopyFileSystemPath(nint url, int style);

    [DllImport(CoreServices)]
    private static extern nint UTTypeCreatePreferredIdentifierForTag(nint tagClass, nint tag, nint conformingTo);

    [DllImport(CoreServices)]
    private static extern nint UTTypeCopyDescription(nint type);

    [DllImport(CoreServices)]
    private static extern nint LSCopyAllRoleHandlersForContentType(nint type, uint role);

    [DllImport(CoreServices)]
    private static extern nint LSCopyDefaultRoleHandlerForContentType(nint type, uint role);

    [DllImport(CoreServices)]
    private static extern nint LSCopyApplicationURLsForBundleIdentifier(nint bundleId, nint error);

    [DllImport(ObjC)]
    private static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC)]
    private static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector, nint arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SendBool(nint receiver, nint selector, nint arg1, nint arg2, nint arg3);

    /// <summary>A new CFString holding text; the caller releases it.</summary>
    public static unsafe nint String(string text)
    {
        fixed (char* chars = text)
            return CFStringCreateWithCharacters(0, chars, text.Length);
    }

    /// <summary>A CFString's text; empty for none.</summary>
    public static unsafe string Read(nint text)
    {
        if (text == 0)
            return "";
        var length = CFStringGetLength(text);
        var buffer = new char[length];
        fixed (char* chars = buffer)
            CFStringGetCharacters(text, new CFRange { Location = 0, Length = length }, chars);
        return new string(buffer);
    }

    /// <summary>The uniform type a filename extension (dotless) is, as
    /// a new CFString, or 0.</summary>
    private static nint TypeOfExtension(string extension)
    {
        var tagClass = String("public.filename-extension");
        var tag = String(extension);
        try
        {
            return UTTypeCreatePreferredIdentifierForTag(tagClass, tag, 0);
        }
        finally
        {
            CFRelease(tag);
            CFRelease(tagClass);
        }
    }

    /// <summary>What the system calls a kind of file - "Plain Text
    /// Document" for txt - or null when it knows none.</summary>
    public static string? DescribeExtension(string extension)
    {
        var type = TypeOfExtension(extension);
        if (type == 0)
            return null;
        try
        {
            // An extension nothing declares gets a dynamic type
            // ("dyn.a0..."), whose description is not a name.
            if (Read(type).StartsWith("dyn.", StringComparison.Ordinal))
                return null;
            var description = UTTypeCopyDescription(type);
            if (description == 0)
                return null;
            var text = Read(description);
            CFRelease(description);
            return text.Length == 0 ? null : char.ToUpperInvariant(text[0]) + text[1..];
        }
        finally
        {
            CFRelease(type);
        }
    }

    /// <summary>The applications that open a kind of file, as bundle
    /// paths, the default first; each bundle identifier contributes its
    /// first installed copy.</summary>
    public static IReadOnlyList<string> ApplicationsFor(string extension)
    {
        var apps = new List<string>();
        var type = TypeOfExtension(extension);
        if (type == 0)
            return apps;
        try
        {
            var ids = new List<string>();
            var preferred = LSCopyDefaultRoleHandlerForContentType(type, AllRoles);
            if (preferred != 0)
            {
                ids.Add(Read(preferred));
                CFRelease(preferred);
            }
            var all = LSCopyAllRoleHandlersForContentType(type, AllRoles);
            if (all != 0)
            {
                for (nint i = 0, count = CFArrayGetCount(all); i < count; i++)
                    ids.Add(Read(CFArrayGetValueAtIndex(all, i)));
                CFRelease(all);
            }
            foreach (var id in ids.Distinct(StringComparer.OrdinalIgnoreCase))
                if (ApplicationFor(id) is { } path && !apps.Contains(path))
                    apps.Add(path);
        }
        finally
        {
            CFRelease(type);
        }
        return apps;
    }

    private static string? ApplicationFor(string bundleId)
    {
        var id = String(bundleId);
        try
        {
            var urls = LSCopyApplicationURLsForBundleIdentifier(id, 0);
            if (urls == 0)
                return null;
            try
            {
                if (CFArrayGetCount(urls) == 0)
                    return null;
                var path = CFURLCopyFileSystemPath(CFArrayGetValueAtIndex(urls, 0), PosixPathStyle);
                var text = Read(path);
                if (path != 0)
                    CFRelease(path);
                return text.Length == 0 ? null : text;
            }
            finally
            {
                CFRelease(urls);
            }
        }
        finally
        {
            CFRelease(id);
        }
    }

    /// <summary>Moves a file or folder to the Trash, as the Finder's
    /// Move to Trash does (NSFileManager trashItemAtURL). False when it
    /// could not.</summary>
    public static bool MoveToTrash(string path)
    {
        var text = String(path);
        var url = CFURLCreateWithFileSystemPath(0, text, PosixPathStyle, Directory.Exists(path));
        CFRelease(text);
        if (url == 0)
            return false;
        try
        {
            var manager = Send(objc_getClass("NSFileManager"), sel_registerName("defaultManager"));
            return manager != 0 && SendBool(
                manager, sel_registerName("trashItemAtURL:resultingItemURL:error:"), url, 0, 0);
        }
        finally
        {
            CFRelease(url);
        }
    }
}
