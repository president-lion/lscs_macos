using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Lightspeed.Core;

namespace Lightspeed.Files;

/// <summary>
/// The Windows shell implementation of <see cref="IFileOpener"/>:
/// launching files with a chosen program or the system default,
/// showing the real Open With dialog, and enumerating recommended
/// handlers. All interop is source-generated (LibraryImport /
/// GeneratedComInterface), so Native AOT needs no runtime marshalling.
/// </summary>
public sealed partial class WindowsFileOpener : IFileOpener
{
    public bool OpenWithExe(string path, string exe)
    {
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(path) ?? "",
            UseShellExecute = false,
        };
        info.ArgumentList.Add(path);
        return TryStart(info);
    }

    public bool OpenWithSystemDefault(string path)
    {
        // ShellExecute semantics: documents open in their default
        // handler, executables run - from their own directory, so
        // relative resource loading works.
        var info = new ProcessStartInfo(path)
        {
            WorkingDirectory = Path.GetDirectoryName(path) ?? "",
            UseShellExecute = true,
        };
        return TryStart(info);
    }

    /// <summary>A launch that cannot start (missing exe, refused
    /// association, store-app registration with no real path) reports
    /// false instead of throwing through the event loop.</summary>
    private static bool TryStart(ProcessStartInfo info)
    {
        try
        {
            Process.Start(info)?.Dispose();
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception
            or InvalidOperationException or FileNotFoundException
            or PlatformNotSupportedException)
        {
            return false;
        }
    }

    public unsafe void OpenWithSystemDialog(string path)
    {
        EnsureCom();
        fixed (char* file = path)
        {
            var info = new OPENASINFO
            {
                pcszFile = file,
                pcszClass = null,
                oaifInFlags = OAIF_ALLOW_REGISTRATION | OAIF_EXEC,
            };
            _ = SHOpenWithDialog(0, &info);
        }
    }

    public IReadOnlyList<ShellHandler> EnumerateHandlers(string extension)
    {
        EnsureCom();
        var handlers = new List<ShellHandler>();
        // The router stores extensions dotless; the shell wants the dot.
        if (SHAssocEnumHandlers("." + extension.TrimStart('.'),
                ASSOC_FILTER_RECOMMENDED, out var enumerator) != 0 || enumerator is null)
            return handlers;
        while (enumerator.Next(1, out var handler, out var fetched) == 0
            && fetched == 1 && handler is not null)
        {
            if (handler.GetName(out var exe) == 0 && exe.Length > 0)
            {
                // Store-app registrations (Windows 11's "Media Player"
                // and friends) come back without a real executable
                // path. They cannot be Process.Started; they launch
                // through OpenWithHandler instead.
                var isApplication = !Path.IsPathRooted(exe) || !File.Exists(exe);
                var name = handler.GetUIName(out var uiName) == 0 && uiName.Length > 0
                    ? uiName
                    : Path.GetFileNameWithoutExtension(exe);
                handlers.Add(new ShellHandler(name, exe, isApplication));
            }
        }
        return handlers;
    }

    /// <summary>Launch a store-app handler: re-enumerate the
    /// extension's handlers, find the one whose registration id
    /// matches, and hand it the file as a shell data object - the
    /// association API's own launch path, since there is no
    /// executable to start.</summary>
    public bool OpenWithHandler(string path, string handlerId)
    {
        EnsureCom();
        try
        {
            var extension = Executables.ExtensionOf(path);
            if (extension.Length == 0
                || SHAssocEnumHandlers("." + extension,
                    ASSOC_FILTER_RECOMMENDED, out var enumerator) != 0
                || enumerator is null)
                return false;
            while (enumerator.Next(1, out var handler, out var fetched) == 0
                && fetched == 1 && handler is not null)
            {
                if (handler.GetName(out var name) != 0
                    || !string.Equals(name, handlerId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (SHCreateItemFromParsingName(path, 0, in IidShellItem, out var item) != 0
                    || item is null)
                    return false;
                if (item.BindToHandler(0, in BhidDataObject, in IidDataObject,
                        out var dataObject) != 0 || dataObject == 0)
                    return false;
                var invoked = handler.Invoke(dataObject) == 0;
                Marshal.Release(dataObject);
                return invoked;
            }
            return false;
        }
        catch (COMException)
        {
            return false;
        }
    }

    /// <summary>The shell's apps folder is the Start menu as Windows
    /// itself assembles it: the two shortcut folders and the packaged
    /// apps, merged and named. An item's display name is what the Start
    /// menu shows; its parsing name relative to the folder is the id
    /// that launches it.</summary>
    public unsafe IReadOnlyList<StartMenuEntry> EnumerateStartMenu()
    {
        EnsureCom();
        var entries = new List<StartMenuEntry>();
        try
        {
            if (SHCreateItemFromParsingName(AppsFolder, 0, in IidShellItem, out var folder) != 0
                || folder is null)
                return entries;
            if (folder.BindToHandler(0, in BhidEnumItems, in IidEnumShellItems,
                    out var pointer) != 0 || pointer == 0)
                return entries;
            var items = ComInterfaceMarshaller<IEnumShellItems>.ConvertToManaged((void*)pointer);
            Marshal.Release(pointer);
            while (items is not null && items.Next(1, out var item, out var fetched) == 0
                && fetched == 1 && item is not null)
            {
                var name = DisplayName(item, SIGDN_NORMALDISPLAY);
                var id = DisplayName(item, SIGDN_PARENTRELATIVEPARSING);
                if (name.Length > 0 && id.Length > 0)
                    entries.Add(new StartMenuEntry(name, id));
            }
        }
        catch (COMException)
        {
        }
        return entries;
    }

    public bool LaunchStartMenuApp(string appId) =>
        // The shell resolves the id, whatever kind it is: a packaged
        // app is activated, a shortcut's target is run as the shortcut
        // would have run it.
        TryStart(new ProcessStartInfo(AppsFolder + "\\" + appId) { UseShellExecute = true });

    private static string DisplayName(IShellItem item, int form)
    {
        if (item.GetDisplayName(form, out var pointer) != 0 || pointer == 0)
            return "";
        var name = Marshal.PtrToStringUni(pointer) ?? "";
        Marshal.FreeCoTaskMem(pointer);
        return name;
    }

    private const string AppsFolder = "shell:AppsFolder";

    // From shobjidl_core.h / objidl.h.
    private const int SIGDN_NORMALDISPLAY = 0;
    private const int SIGDN_PARENTRELATIVEPARSING = unchecked((int)0x80018001);
    private static readonly Guid IidEnumShellItems = new("70629033-e363-4a28-a567-0db78006e6d7");
    private static readonly Guid BhidEnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");
    private static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid IidDataObject = new("0000010e-0000-0000-c000-000000000046");
    private static readonly Guid BhidDataObject = new("b8c0bd9f-ed24-455c-83e6-d5390c4fe8c4");

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(
        string path, nint bindContext, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);

    [GeneratedComInterface]
    [Guid("70629033-e363-4a28-a567-0db78006e6d7")]
    internal partial interface IEnumShellItems
    {
        [PreserveSig]
        int Next(uint count,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem? item,
            out uint fetched);
    }

    /// <summary>BindToHandler and GetDisplayName are used; the rest
    /// keep the vtable honest.</summary>
    [GeneratedComInterface]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    internal partial interface IShellItem
    {
        [PreserveSig]
        int BindToHandler(nint bindContext, in Guid bhid, in Guid riid, out nint ppv);

        [PreserveSig]
        int GetParent(out nint parent);

        [PreserveSig]
        int GetDisplayName(int form, out nint name);

        [PreserveSig]
        int GetAttributes(uint mask, out uint attributes);

        [PreserveSig]
        int Compare(nint other, uint hint, out int order);
    }

    /// <summary>Shell APIs want COM initialized on the calling thread;
    /// initialize once and leave it for the thread's lifetime
    /// (S_FALSE / RPC_E_CHANGED_MODE mean someone else already did).</summary>
    private static void EnsureCom() => _ = CoInitializeEx(0, COINIT_APARTMENTTHREADED);

    // Constants from shlobj_core.h / objbase.h.
    private const uint OAIF_ALLOW_REGISTRATION = 0x1;
    private const uint OAIF_EXEC = 0x4;
    private const int ASSOC_FILTER_RECOMMENDED = 0x1;
    private const uint COINIT_APARTMENTTHREADED = 0x2;

    private unsafe struct OPENASINFO
    {
        public char* pcszFile;
        public char* pcszClass;
        public uint oaifInFlags;
    }

    [LibraryImport("shell32.dll")]
    private static unsafe partial int SHOpenWithDialog(nint hwnd, OPENASINFO* info);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHAssocEnumHandlers(
        string extra, int filter,
        [MarshalAs(UnmanagedType.Interface)] out IEnumAssocHandlers? enumerator);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint apartment);

    [GeneratedComInterface]
    [Guid("973810ae-9599-4b88-9e4d-6ee98c9552da")]
    internal partial interface IEnumAssocHandlers
    {
        [PreserveSig]
        int Next(uint count,
            [MarshalAs(UnmanagedType.Interface)] out IAssocHandler? handler,
            out uint fetched);
    }

    /// <summary>Only the first two vtable slots are declared-and-used;
    /// the trailing methods are transcribed from shobjidl_core.h to
    /// keep the vtable honest if a later slot is ever called.</summary>
    [GeneratedComInterface]
    [Guid("F04061AC-1659-4a3f-A954-775AA57FC083")]
    internal partial interface IAssocHandler
    {
        [PreserveSig]
        int GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);

        [PreserveSig]
        int GetUIName([MarshalAs(UnmanagedType.LPWStr)] out string uiName);

        [PreserveSig]
        int GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] out string path, out int index);

        [PreserveSig]
        int IsRecommended();

        [PreserveSig]
        int MakeDefault([MarshalAs(UnmanagedType.LPWStr)] string description);

        [PreserveSig]
        int Invoke(nint dataObject);

        [PreserveSig]
        int CreateInvoker(nint dataObject, out nint invoker);
    }
}

/// <summary>Deletion through the shell: to the recycle bin by default
/// (on macOS, the Trash).
/// SHFileOperationW rather than IFileOperation - a flat import, no COM
/// object model, same bin.</summary>
public static partial class ShellFileOps
{
    /// <summary>Moves the paths to the recycle bin. False when the
    /// shell refused or the user's policy blocked it - callers fall
    /// back to asking about permanent deletion, never silently doing
    /// it.</summary>
    public static unsafe bool MoveToRecycleBin(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return true;
        if (OperatingSystem.IsMacOS())
            return paths.All(MacInterop.MoveToTrash);
        // pFrom is a double-null-terminated list.
        var joined = string.Join('\0', paths) + "\0\0";
        fixed (char* from = joined)
        {
            var op = new SHFILEOPSTRUCTW
            {
                wFunc = FO_DELETE,
                pFrom = from,
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
            };
            return SHFileOperationW(&op) == 0 && op.fAnyOperationsAborted == 0;
        }
    }

    // Constants from shellapi.h.
    private const uint FO_DELETE = 3;
    private const ushort FOF_ALLOWUNDO = 0x40;
    private const ushort FOF_NOCONFIRMATION = 0x10;
    private const ushort FOF_SILENT = 0x4;
    private const ushort FOF_NOERRORUI = 0x400;

    private unsafe struct SHFILEOPSTRUCTW
    {
        public nint hwnd;
        public uint wFunc;
        public char* pFrom;
        public char* pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public nint hNameMappings;
        public char* lpszProgressTitle;
    }

    [LibraryImport("shell32.dll")]
    private static unsafe partial int SHFileOperationW(SHFILEOPSTRUCTW* op);

    /// <summary>The shell's name for an extension's kind of file -
    /// "Text Document" for txt, "Application" for exe - or null when
    /// the registry has none, as for an extension nothing claims. The
    /// extension arrives dotless, as the router stores it.</summary>
    public static unsafe string? FriendlyTypeName(string extension)
    {
        extension = extension.TrimStart('.');
        if (extension.Length == 0)
            return null;
        if (OperatingSystem.IsMacOS())
            return MacInterop.DescribeExtension(extension);
        var buffer = stackalloc char[260];
        uint length = 260;
        fixed (char* assoc = "." + extension)
        {
            if (AssocQueryStringW(0, ASSOCSTR_FRIENDLYDOCNAME, assoc, null, buffer, &length) != 0
                || length <= 1)
                return null;
        }
        // The length counts the terminator.
        return new string(buffer, 0, (int)length - 1);
    }

    private const uint ASSOCSTR_FRIENDLYDOCNAME = 3;

    [LibraryImport("shlwapi.dll")]
    private static unsafe partial int AssocQueryStringW(uint flags, uint str, char* assoc,
        char* extra, char* buffer, uint* length);
}
