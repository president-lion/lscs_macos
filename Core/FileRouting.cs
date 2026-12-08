using System.Text.Json.Serialization;

namespace Lightspeed.Core;

/// <summary>Where a path should open. <c>Internal</c> spawns a
/// Lightspeed program, <c>External</c> launches an executable with the
/// path as its argument, <c>RunExecutable</c> runs the path itself, and
/// <c>SystemDialog</c> hands off to the Windows Open With dialog.</summary>
public abstract record OpenRoute
{
    public sealed record Internal(string Program) : OpenRoute;
    public sealed record External(string Exe) : OpenRoute;

    /// <summary>A shell association handler with no launchable
    /// executable (a store app): invoked through the shell by its
    /// registration id.</summary>
    public sealed record Handler(string Id) : OpenRoute;

    public sealed record RunExecutable : OpenRoute;
    public sealed record SystemDialog : OpenRoute;
}

/// <summary>The OS shell boundary: launching files and enumerating
/// Open With handlers. The Windows implementation lives in
/// Lightspeed.Files; tests substitute their own.</summary>
public interface IFileOpener
{
    /// <summary>Launch the file with the executable. False when the
    /// process could not start - callers announce the failure; a bad
    /// handler must never take the shell down.</summary>
    bool OpenWithExe(string path, string exe);

    /// <summary>Open the path with its system default. False when the
    /// shell refused.</summary>
    bool OpenWithSystemDefault(string path);

    /// <summary>Open the path with an association handler that has no
    /// launchable executable (a store app), by the id
    /// <see cref="EnumerateHandlers"/> reported. False when the
    /// handler is gone or the shell refused.</summary>
    bool OpenWithHandler(string path, string handlerId);

    void OpenWithSystemDialog(string path);

    /// <summary>Recommended handlers for a no-dot, lowercase extension.</summary>
    IReadOnlyList<ShellHandler> EnumerateHandlers(string extension);

    /// <summary>Everything the Start menu lists: the shortcut folders
    /// and the packaged apps, as the shell's apps folder merges them.
    /// Slow (about half a second), and never called on the app thread:
    /// <see cref="StartMenuCatalogue"/> is the only caller.</summary>
    IReadOnlyList<StartMenuEntry> EnumerateStartMenu();

    /// <summary>Start a Start menu entry by its id. False when the
    /// shell refused.</summary>
    bool LaunchStartMenuApp(string appId);
}

/// <summary>An Open With candidate from the shell: a display name and
/// the identity that launches it and is remembered. For a classic
/// handler the identity is the executable path; for a store app
/// (<paramref name="IsApplication"/>) it is the registration id,
/// launched through <see cref="IFileOpener.OpenWithHandler"/>.</summary>
public sealed record ShellHandler(string Name, string Exe, bool IsApplication = false);

/// <summary>A do-nothing opener: the bootstrap placeholder until the
/// Windows implementation lands in Lightspeed.Files, and a base for
/// test fakes.</summary>
public sealed class NullFileOpener : IFileOpener
{
    public bool OpenWithExe(string path, string exe) => true;

    public bool OpenWithSystemDefault(string path) => true;

    public bool OpenWithHandler(string path, string handlerId) => true;

    public void OpenWithSystemDialog(string path)
    {
    }

    public IReadOnlyList<ShellHandler> EnumerateHandlers(string extension) =>
        Array.Empty<ShellHandler>();

    public IReadOnlyList<StartMenuEntry> EnumerateStartMenu() => Array.Empty<StartMenuEntry>();

    public bool LaunchStartMenuApp(string appId) => true;
}

/// <summary>Extensions whose content is the program: activating one
/// runs it rather than opening it in something. PowerShell scripts are
/// deliberately absent - stock Windows does not run them on
/// activation, and neither do we. On macOS a .command file runs too,
/// as it does from the Finder, and an application is a folder whose
/// name ends .app (<see cref="IsAppBundle"/>); the Windows kinds stay,
/// so a Windows program found there says it could not run rather than
/// being opened as a document.</summary>
public static class Executables
{
    private static readonly string[] Extensions =
        OperatingSystem.IsMacOS()
            ? new[] { "exe", "com", "bat", "cmd", "msi", "command" }
            : new[] { "exe", "com", "bat", "cmd", "msi" };

    public static bool IsExecutableExtension(string extension) =>
        Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a folder is a macOS application, which the
    /// Finder runs rather than opens. Never on Windows.</summary>
    public static bool IsAppBundle(string path, bool isDirectory) =>
        isDirectory && OperatingSystem.IsMacOS()
        && Path.GetExtension(Path.TrimEndingDirectorySeparator(path))
            .Equals(".app", StringComparison.OrdinalIgnoreCase);

    public static bool IsExecutablePath(string path) =>
        IsExecutableExtension(ExtensionOf(path));

    /// <summary>The path's extension, lowercase, without the dot;
    /// empty when there is none.</summary>
    public static string ExtensionOf(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Length == 0 ? "" : ext[1..].ToLowerInvariant();
    }
}

/// <summary>
/// Resolves how a path opens. The ladder for a file: the user's
/// remembered choice for the file itself, then the remembered choice
/// for its extension, then the executable rule, then the
/// program registry by extension. A folder takes the remembered
/// choice for that folder, then the strongest folder-opening program
/// that can open it (remote folders only go where they can be listed). Executables run on activation as they do
/// in Windows, whatever programs claim them - a program claiming
/// "exe" (Terminal does) is offered in Open With and becomes the
/// default only as a remembered choice. Null means unresolved - the caller shows
/// the Open With chooser. Extension keys are lowercase and dotless
/// throughout.
/// </summary>
public sealed class FileRouter
{
    private readonly IReadOnlyList<ProgramDefinition> _programs;
    private readonly Dictionary<string, SavedOpener> _overrides =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SavedOpener> _fileOverrides =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SavedOpener> _folderOverrides =
        new(StringComparer.OrdinalIgnoreCase);

    public FileRouter(IReadOnlyList<ProgramDefinition> programs) => _programs = programs;

    public IReadOnlyList<ProgramDefinition> Programs => _programs;

    public OpenRoute? Resolve(string path, bool isDirectory)
    {
        if (isDirectory)
        {
            if (_folderOverrides.TryGetValue(NormalizePath(path), out var forFolder)
                && RouteFor(forFolder) is OpenRoute.Internal(var chosen)
                && _programs.Any(p => p.Name == chosen && p.CanOpenFolder(path)))
                return new OpenRoute.Internal(chosen);
            if (Executables.IsAppBundle(path, isDirectory))
                return new OpenRoute.RunExecutable();
            // Highest declared priority wins; OrderByDescending is
            // stable, so ties keep registration order.
            var opener = _programs
                .Where(p => p.CanOpenFolder(path))
                .OrderByDescending(p => p.FolderPriority)
                .FirstOrDefault();
            return opener is null ? null : new OpenRoute.Internal(opener.Name);
        }

        var extension = Executables.ExtensionOf(path);

        if (_fileOverrides.TryGetValue(NormalizePath(path), out var forFile)
            && RouteFor(forFile) is { } fileRoute)
            return fileRoute;

        if (_overrides.TryGetValue(extension, out var saved))
        {
            var route = RouteFor(saved);
            if (route is not null)
                return route;
        }

        if (Executables.IsExecutableExtension(extension))
            return new OpenRoute.RunExecutable();

        var program = _programs
            .Where(p => p.CanOpen(extension))
            .OrderByDescending(p => p.FilePriority(extension))
            .FirstOrDefault();
        return program is null ? null : new OpenRoute.Internal(program.Name);
    }

    /// <summary>The route a remembered choice denotes, or null when it
    /// no longer resolves (an internal program that went away) so the
    /// ladder falls through.</summary>
    private OpenRoute? RouteFor(SavedOpener saved) => saved.Kind switch
    {
        OpenerKind.Internal when _programs.Any(p =>
            string.Equals(p.Name, saved.Program, StringComparison.Ordinal)) =>
            new OpenRoute.Internal(saved.Program!),
        OpenerKind.External when !string.IsNullOrEmpty(saved.Exe) =>
            new OpenRoute.External(saved.Exe!),
        OpenerKind.Handler when !string.IsNullOrEmpty(saved.Exe) =>
            new OpenRoute.Handler(saved.Exe!),
        OpenerKind.Executable => new OpenRoute.RunExecutable(),
        _ => null,
    };

    public void SetOverride(string extension, SavedOpener opener) =>
        _overrides[Normalize(extension)] = opener;

    public void ClearOverride(string extension) =>
        _overrides.Remove(Normalize(extension));

    public SavedOpener? OverrideFor(string extension) =>
        _overrides.TryGetValue(Normalize(extension), out var saved) ? saved : null;

    /// <summary>A remembered choice for one file, ahead of its
    /// extension's.</summary>
    public void SetFileOverride(string path, SavedOpener opener) =>
        _fileOverrides[NormalizePath(path)] = opener;

    public void ClearFileOverride(string path) =>
        _fileOverrides.Remove(NormalizePath(path));

    public SavedOpener? FileOverrideFor(string path) =>
        _fileOverrides.TryGetValue(NormalizePath(path), out var saved) ? saved : null;

    /// <summary>A remembered choice for one folder, ahead of the
    /// folder-opening programs' priorities. Only an internal program
    /// opens a folder, so only an internal choice is honoured.</summary>
    public void SetFolderOverride(string path, SavedOpener opener) =>
        _folderOverrides[NormalizePath(path)] = opener;

    public void ClearFolderOverride(string path) =>
        _folderOverrides.Remove(NormalizePath(path));

    public SavedOpener? FolderOverrideFor(string path) =>
        _folderOverrides.TryGetValue(NormalizePath(path), out var saved) ? saved : null;

    private static string Normalize(string extension) =>
        extension.TrimStart('.').ToLowerInvariant();

    // GetFullPath would resolve "nas:/a" against the working directory
    // (section 5.1), so a remote path is only made separator-uniform.
    private static string NormalizePath(string path) => Drives.IsLocal(path)
        ? Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar)
        : path.Replace('/', '\\').TrimEnd('\\');

    public RoutingSettings ToSettings() => new()
    {
        Overrides = _overrides
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new OverrideEntry { Extension = pair.Key, Opener = pair.Value })
            .ToList(),
        FileOverrides = _fileOverrides
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new FileOverrideEntry { Path = pair.Key, Opener = pair.Value })
            .ToList(),
        FolderOverrides = _folderOverrides
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new FileOverrideEntry { Path = pair.Key, Opener = pair.Value })
            .ToList(),
    };

    public void LoadSettings(RoutingSettings settings)
    {
        _overrides.Clear();
        foreach (var entry in settings.Overrides)
            _overrides[Normalize(entry.Extension)] = entry.Opener;
        _fileOverrides.Clear();
        foreach (var entry in settings.FileOverrides)
            if (entry.Path.Length > 0)
                _fileOverrides[NormalizePath(entry.Path)] = entry.Opener;
        _folderOverrides.Clear();
        foreach (var entry in settings.FolderOverrides)
            if (entry.Path.Length > 0)
                _folderOverrides[NormalizePath(entry.Path)] = entry.Opener;
    }
}

/// <summary>The persisted shape of the router's overrides, a
/// settings-store document named "routing".</summary>
public sealed class RoutingSettings
{
    public List<OverrideEntry> Overrides { get; set; } = new();
    public List<FileOverrideEntry> FileOverrides { get; set; } = new();
    public List<FileOverrideEntry> FolderOverrides { get; set; } = new();
}

public sealed class FileOverrideEntry
{
    public string Path { get; set; } = "";
    public SavedOpener Opener { get; set; } = new();
}

public sealed class OverrideEntry
{
    public string Extension { get; set; } = "";
    public SavedOpener Opener { get; set; } = new();
}

public enum OpenerKind
{
    Internal,
    External,
    Executable,

    /// <summary>A store-app association handler, stored by its
    /// registration id in <see cref="SavedOpener.Exe"/>.</summary>
    Handler,
}

/// <summary>A remembered Open With choice for one extension.</summary>
public sealed class SavedOpener
{
    public OpenerKind Kind { get; set; }
    public string? Program { get; set; }
    public string? Exe { get; set; }
}

[JsonSourceGenerationOptions(UseStringEnumConverter = true, WriteIndented = true)]
[JsonSerializable(typeof(RoutingSettings))]
public sealed partial class RoutingJsonContext : JsonSerializerContext
{
}
