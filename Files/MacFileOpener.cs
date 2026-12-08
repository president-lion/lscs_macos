using System.Diagnostics;
using Lightspeed.Core;

namespace Lightspeed.Files;

/// <summary>
/// The macOS implementation of <see cref="IFileOpener"/>, the
/// counterpart of <see cref="WindowsFileOpener"/>. Files open as the
/// Finder opens them, through <c>open</c>; Open With lists the
/// applications Launch Services knows for the file's kind
/// (<see cref="MacInterop.ApplicationsFor"/>), and the system's own
/// chooser is AppleScript's <c>choose application</c>, which VoiceOver
/// reads. What Windows calls the Start menu is the applications
/// folders: an entry's id is the application's path.
/// </summary>
public sealed class MacFileOpener : IFileOpener
{
    private const string Open = "/usr/bin/open";

    /// <summary>Where applications live, the user's own folder last;
    /// one level of subfolders is looked in too, for Utilities and the
    /// folders some suites install into.</summary>
    private static IEnumerable<string> ApplicationFolders() => new[]
    {
        "/Applications",
        "/System/Applications",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications"),
    };

    public bool OpenWithExe(string path, string exe)
    {
        // An application is opened with the file, as the Finder's Open
        // With does; anything else is a program given the path.
        if (Executables.IsAppBundle(exe, Directory.Exists(exe)))
            return Run(Open, "-a", exe, path);
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(path) ?? "",
            UseShellExecute = false,
        };
        info.ArgumentList.Add(path);
        return TryStart(info);
    }

    public bool OpenWithSystemDefault(string path) => Run(Open, path);

    /// <summary>A Mac application has no registration apart from its
    /// path, so the id is that path.</summary>
    public bool OpenWithHandler(string path, string handlerId) => OpenWithExe(path, handlerId);

    public void OpenWithSystemDialog(string path)
    {
        // Not waited for: the chooser is the user's to answer, and the
        // file opens from the script once they have.
        var info = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false };
        foreach (var line in new[]
        {
            "on run argv",
            "set chosen to choose application with prompt \"Open " + EscapeForScript(Path.GetFileName(path)) + " with\" as alias",
            "do shell script \"open -a \" & quoted form of POSIX path of chosen & \" \" & quoted form of (item 1 of argv)",
            "end run",
        })
        {
            info.ArgumentList.Add("-e");
            info.ArgumentList.Add(line);
        }
        info.ArgumentList.Add(path);
        TryStart(info);
    }

    public IReadOnlyList<ShellHandler> EnumerateHandlers(string extension) =>
        MacInterop.ApplicationsFor(extension.TrimStart('.'))
            .Select(app => new ShellHandler(Path.GetFileNameWithoutExtension(app), app))
            .ToList();

    public IReadOnlyList<StartMenuEntry> EnumerateStartMenu()
    {
        var entries = new List<StartMenuEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in ApplicationFolders())
            foreach (var app in AppsIn(folder, depth: 2))
                if (seen.Add(Path.GetFileName(app)))
                    entries.Add(new StartMenuEntry(Path.GetFileNameWithoutExtension(app), app));
        return entries;
    }

    private static IEnumerable<string> AppsIn(string folder, int depth)
    {
        string[] children;
        try
        {
            children = Directory.GetDirectories(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var child in children.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetExtension(child).Equals(".app", StringComparison.OrdinalIgnoreCase))
                yield return child;
            else if (depth > 1)
                foreach (var app in AppsIn(child, depth - 1))
                    yield return app;
        }
    }

    public bool LaunchStartMenuApp(string appId) => Run(Open, appId);

    /// <summary>Runs a short command to its end: <c>open</c> answers at
    /// once, with a failure status when nothing could open the path, so
    /// the caller can say so as it can on Windows.</summary>
    private static bool Run(string program, params string[] arguments)
    {
        var info = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(info);
            if (process is null)
                return false;
            if (!process.WaitForExit(5000))
                return true;
            return process.ExitCode == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception
            or InvalidOperationException or FileNotFoundException)
        {
            return false;
        }
    }

    private static bool TryStart(ProcessStartInfo info)
    {
        try
        {
            Process.Start(info)?.Dispose();
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception
            or InvalidOperationException or FileNotFoundException)
        {
            return false;
        }
    }

    private static string EscapeForScript(string text) =>
        text.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
