// Lightspeed's entry point: services, the program registry, and one
// MultiAppHost with Home as the shell root.

using System.Reflection;
using System.Runtime.InteropServices;
using Lightspeed.Core;
using Lightspeed.Embeddings;
using Lightspeed.Files;
using Lightspeed.Home;
using Lightspeed.Settings;
using Srui;

// The executable is WinExe: no console, so a failure before the window
// exists has nowhere of ours to land. The catch at the bottom is the
// answer - without it the process would exit with no output anywhere,
// which reads as "I ran it and nothing happened".
try
{
    // One Lightspeed per session: it may be hidden in the system tray,
    // or Windows may be starting this process to open a file in the
    // one already running. Either way that one gets the command line
    // and comes forward, and this process is done.
    var arguments = LaunchArguments.Absolute(args);
    using var instance = SingleInstance.Claim(SingleInstance.DefaultName, arguments, out var busy);
    if (instance is null)
    {
        if (busy is not null)
            Native.ShowError(busy);
        return busy is null ? 0 : 1;
    }

    // Everything Lightspeed keeps lives in one folder, .lightspeed in
    // the home directory. What the old application-data folders held
    // moves in before anything reads a setting; after the first run
    // this is a few existence checks.
    var profile = Profile.User;
    var migrationProblems = profile.MigrateFrom(Profile.OldRoaming, Profile.OldLocal);

    var store = SettingsStore.ForUser();
    // The one settings service for the whole process: every consumer
    // shares its document cache, so nothing is ever loaded twice.
    var settings = new SettingsService(store);
    var log = new IndexLog(profile.Logs);
    foreach (var problem in migrationProblems)
        log.Append(problem);

    // The index covers what the user subscribed (Settings → Indexed
    // folders; empty by default) plus whatever find pulls in for the
    // session. Browsing needs no coverage at all.
    // The drive registry is one object shared by the index (remote
    // listings) and the shell (routing, transfers).
    using var rclone = new RcloneHost(profile.Rclone);
    var drives = new Drives(
        settings.Get(DriveSettings.Key, DriveJsonContext.Default.DriveSettings),
        profile.DriveCache, rclone);
    using var index = new FileIndexService(log: log.Append, drives: drives);
    var subscriptions = new IndexSubscriptions(index, settings);
    index.Start();
    subscriptions.Startup();

#if DEBUG
    // From-source runs carry when they were built in the window title,
    // so "which build am I on?" is answerable from the title bar, and
    // the answer means the same on every machine.
    using var host = new MultiAppHost(BuildStamp.OfShell() is { } built
        ? $"Lightspeed, built {BuildStamp.Format(built)}"
        : "Lightspeed");
#else
    using var host = new MultiAppHost("Lightspeed");
#endif

    // What every program may ask the shell for. Compiled-in programs come
    // through the same entry points loaded ones do, so there is one path
    // rather than two.
    // The trust is built first: the watched folders install against
    // it, before anything loads.
    var trust = PackageTrust.Default.WithApprovals(TrustApprovals.From(settings), settings.Flush);
    var report = new ProgramReport();
    var watch = new ProgramWatch(
        () => WatchedFolders(settings), report, ProgramPackage.DefaultRoot, trust, log.Append);
    var services = new ProgramServices
    {
        Index = index,
        Subscriptions = subscriptions,
        IndexLog = log,
        Settings = settings,
        // CalmComputers' keys, plus what the user chose to trust,
        // saved the moment they choose it.
        Trust = trust,
        Programs = report,
        Watch = watch,
    };
    IProgramEntry[] builtIn =
    {
        new HomeEntry(),
        new SettingsEntry(),
    };
    var definitions = builtIn.SelectMany(entry => entry.Programs(services)).ToList();

    // What a build put in a watched folder lands first, so this launch
    // runs it. Then the installed programs: a program that fails to
    // load is refused and reported, and the shell starts without it -
    // it must start, reach Home, and be usable with an empty or
    // damaged programs folder.
    watch.InstallWaiting();
    var loader = new ProgramLoader(services);
    loader.AddBuiltIn(definitions);
    var loaded = loader.LoadAll(new[] { new ProgramRoot(services.ProgramsRoot) });
    foreach (var program in loaded)
        definitions.AddRange(program.Definitions);
    // Stale versions go now, while nothing but the loaded ones is held.
    ProgramPackage.Sweep(
        services.ProgramsRoot, loader.DirectoriesToKeep(services.ProgramsRoot, loaded));

    var shell = new Shell(host, definitions, settings,
        OperatingSystem.IsMacOS() ? new MacFileOpener() : new WindowsFileOpener(), drives: drives);
    // Sentence embeddings for any program that ranks by meaning: one
    // runtime and one copy of each model for the process.
    using var embeddings = new OnnxEmbeddingService(Profile.User.Models, settings);
    shell.Embeddings = embeddings;
    // Reloads go through the loader; it hears when a program's last
    // instance closes, which is when a deferred update applies.
    loader.Attach(shell);
    // Listed now, off this thread, so the first search finds it there.
    shell.StartMenu.RefreshInBackground();
    shell.HomeProgram = "Home";
    shell.OpenWithChooser = (path, isDirectory) =>
    {
        if (shell.Active is { } active)
            OpenWithDialog.Push(active.App, shell, path, isDirectory);
    };
    shell.PackageOpened = (hosted, path) => ProgramInstallDialog.Push(
        hosted.App, path, services.ProgramsRoot, services.Trust, services.Programs);
    shell.InstallRequested = program => services.Installer.Install(shell, program);

    // Index announcements should be heard wherever the user is. Home is
    // the one program whose failure is not survivable - there would be no
    // shell root to fall back to and nowhere to say so - so it is the one
    // spawn that refuses to carry on.
    if (shell.Spawn("Home") is not { } home)
        throw new InvalidOperationException("Home failed to start; there is no shell without it.");
    home.AnnouncesInBackground = true;

    // An announcement is heard once; a refusal needs somewhere to be read.
    // The same list is on Settings' Programs page afterwards.
    if (services.Programs.Refused.Count > 0)
        home.App.ShowMessage(
            "Did not load: " + string.Join(" ", services.Programs.Refused.Select(r => r + ".")));

    // What this launch was asked to open, then whatever later launches
    // hand over while this one runs.
    if (arguments.Count > 0)
        shell.OpenFromOutside(arguments, raise: false);
    shell.Launches = instance.Take;

    host.Run();
    // The guarded quit already flushed while the apps were alive. This
    // catches the paths that bypass it - a killed window, a host that
    // stops for its own reasons - where a silent failure is the best
    // available outcome because there is no longer anywhere to speak.
    shell.SaveState();
}
catch (Exception e)
{
    // Everything to a file, because a message box holds one sentence
    // and a stack trace is not it; then the box, which a screen reader
    // reads without anything of ours running.
    var line = $"Lightspeed failed to start: {e.Message}";
    try
    {
        var dir = Profile.User.Logs;
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "crash.txt");
        File.WriteAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n{e}\r\n");
        line += $" Details are in {file}.";
    }
    catch
    {
        line += " " + e;
    }
    Native.ShowError(line);
    return 1;
}
return 0;

/// <summary>The folders programs install from by themselves: the
/// user's, from the server document, read live so a change in
/// Settings applies at the next look; and for a Debug build the
/// repository's artifacts\dev\, where every Debug build of a program
/// packs itself (stamped into the assembly by the project file). A
/// Release build has no default.</summary>
static IReadOnlyList<string> WatchedFolders(SettingsService settings)
{
    var folders = new List<string>();
    if (ServerSettings.From(settings).InstallFolder is { Length: > 0 } chosen)
        folders.Add(chosen);
    foreach (var metadata in Assembly.GetExecutingAssembly()
        .GetCustomAttributes<AssemblyMetadataAttribute>())
        if (metadata.Key == "DevPackages" && metadata.Value is { Length: > 0 } dev)
            folders.Add(Path.GetFullPath(dev));
    return folders;
}

/// <summary>The crash reporter's one import. Everything else the shell
/// shows goes through SRUI; this box exists for when SRUI never came
/// up. On macOS the box is an AppleScript alert, which VoiceOver reads
/// as it reads any other.</summary>
internal static partial class Native
{
    internal const uint MB_ICONERROR = 0x10;

    internal static void ShowError(string text)
    {
        if (!OperatingSystem.IsMacOS())
        {
            _ = MessageBoxW(0, text, "Lightspeed", MB_ICONERROR);
            return;
        }
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false };
            foreach (var argument in new[]
            {
                "-e", "on run argv",
                "-e", "display alert \"Lightspeed\" message (item 1 of argv) as critical",
                "-e", "end run",
                text,
            })
                info.ArgumentList.Add(argument);
            System.Diagnostics.Process.Start(info)?.WaitForExit();
        }
        catch
        {
            // Nowhere left to say it.
        }
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int MessageBoxW(nint hwnd, string text, string caption, uint type);
}
