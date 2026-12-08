using Lightspeed.Testing;
using Lightspeed.Core;
using Lightspeed.Files;
using Srui;
using Xunit;

namespace Lightspeed.Tests;

public sealed class OpenWithDialogTests
{
    private sealed class HandlerOpener : IFileOpener
    {
        public List<string> Calls { get; } = new();

        /// <summary>Set false to simulate a launch the OS refused.</summary>
        public bool Succeeds { get; set; } = true;

        public bool OpenWithExe(string path, string exe)
        {
            Calls.Add($"exe:{exe}:{path}");
            return Succeeds;
        }

        public bool OpenWithSystemDefault(string path)
        {
            Calls.Add($"default:{path}");
            return Succeeds;
        }

        public bool OpenWithHandler(string path, string handlerId)
        {
            Calls.Add($"handler:{handlerId}:{path}");
            return Succeeds;
        }

        public void OpenWithSystemDialog(string path) => Calls.Add($"dialog:{path}");

        public IReadOnlyList<ShellHandler> EnumerateHandlers(string extension) =>
            new[]
            {
                new ShellHandler("Notepad", TestPaths.Native(@"C:\notepad.exe")),
                new ShellHandler("Photos", "AppX-photos-registration", IsApplication: true),
            };

        public IReadOnlyList<StartMenuEntry> EnumerateStartMenu() =>
            Array.Empty<StartMenuEntry>();

        public bool LaunchStartMenuApp(string appId) => Succeeds;
    }

    private static ProgramDefinition Editor => new()
    {
        Name = "Editor",
        Capabilities = new Capability[] { new Capability.OpensFiles("txt") },
        Build = context => _ = new ListBox(context.App, "Editor list", Array.Empty<string>()),
    };

    private static (ShellTestUi ui, HandlerOpener opener) Setup()
    {
        var opener = new HandlerOpener();
        var ui = new ShellTestUi(opener, Editor);
        return (ui, opener);
    }

    [Fact]
    public void ListsInternalShellAndCatchAllEntries()
    {
        var (ui, _) = Setup();
        using var _ui = ui;
        var hosted = ui.Spawn("Editor")!;
        ui.Drain();

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\notes.txt"), isDirectory: false);
        ui.Expect("list Editor, internal 1 of 4");

        ui.Input(InputKind.SpeakFocus);
        ui.Expect("list Editor, internal 1 of 4");
        ui.Press("down");
        ui.Input(InputKind.SpeakFocus);
        ui.Expect("list Notepad 2 of 4");
        ui.Press("down");
        ui.Input(InputKind.SpeakFocus);
        ui.Expect("list Photos 3 of 4");
    }

    [Fact]
    public void APickCountsAsAnOpenInRecency()
    {
        var (ui, _) = Setup();
        using var _ui = ui;
        var hosted = ui.Spawn("Editor")!;

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\Notes.txt"), isDirectory: false);
        Assert.Empty(ui.Shell.Recency.RecentPaths);
        ui.Press("enter"); // Editor, internal

        var recent = Assert.Single(ui.Shell.Recency.RecentPaths);
        Assert.Equal(TestPaths.Native(@"C:\Notes.txt"), recent.Path);
        Assert.False(recent.IsDirectory);
    }

    [Fact]
    public void ARefusedLaunchAnnouncesInsteadOfCrashing()
    {
        var (ui, opener) = Setup();
        using var _ui = ui;
        opener.Succeeds = false;
        var hosted = ui.Spawn("Editor")!;
        ui.Drain();

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\notes.txt"), isDirectory: false);
        ui.Expect("list Editor, internal 1 of 4");
        ui.Press("down"); // Editor, internal -> Notepad
        ui.Input(InputKind.SpeakFocus);
        ui.Expect("list Notepad 2 of 4");
        ui.Press("enter");

        Assert.Contains(opener.Calls, c => c.StartsWith("exe:"));
        // The failure leads; the close then re-reads the ground the
        // user is back on.
        ui.Expect("Could not start notepad", "Editor list list empty");
    }

    [Fact]
    public void PickingAShellHandlerLaunchesIt()
    {
        var (ui, opener) = Setup();
        using var _ui = ui;
        var hosted = ui.Spawn("Editor")!;

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\notes.txt"), isDirectory: false);
        ui.Press("down"); // Editor, internal -> Notepad
        ui.Press("enter");

        Assert.Equal(new[] { TestPaths.Native(@"exe:C:\notepad.exe:C:\notes.txt") }, opener.Calls);
    }

    [Fact]
    public void StoreAppsListAndInvokeThroughTheHandlerPath()
    {
        var (ui, opener) = Setup();
        using var _ui = ui;
        var hosted = ui.Spawn("Editor")!;

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\notes.txt"), isDirectory: false);
        ui.Press("down"); // Editor, internal -> Notepad
        ui.Press("down"); // -> Photos (store app)
        ui.Input(InputKind.SpeakFocus);
        ui.Expect("list Photos 3 of 4");
        ui.Press("enter");

        Assert.Equal(
            new[] { TestPaths.Native(@"handler:AppX-photos-registration:C:\notes.txt") }, opener.Calls);
    }

    [Fact]
    public void RememberedStoreAppsRouteThroughTheHandlerPath()
    {
        var (ui, opener) = Setup();
        using var _ui = ui;
        var hosted = ui.Spawn("Editor")!;

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\notes.txt"), isDirectory: false);
        ui.Press("down");
        ui.Press("down"); // Photos
        ui.Press("tab"); // this-file checkbox
        ui.Press("tab"); // the extension checkbox
        ui.Press("space");
        ui.Press("shift+tab");
        ui.Press("shift+tab");
        ui.Press("enter");

        var saved = ui.Shell.Router.OverrideFor("txt");
        Assert.Equal(OpenerKind.Handler, saved!.Kind);
        Assert.Equal("AppX-photos-registration", saved.Exe);

        // The override now routes future opens straight to the store
        // app - no chooser.
        opener.Calls.Clear();
        ui.Shell.OpenPath(TestPaths.Native(@"C:\notes.txt"), isDirectory: false);
        Assert.Equal(
            new[] { TestPaths.Native(@"handler:AppX-photos-registration:C:\notes.txt") }, opener.Calls);
    }

    [Fact]
    public void RememberWritesTheOverride()
    {
        var (ui, _) = Setup();
        using var _ui = ui;
        var hosted = ui.Spawn("Editor")!;

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\notes.txt"), isDirectory: false);
        ui.Press("down"); // Notepad
        // Tab past the this-file checkbox to the extension one, tick
        // it with Space, come back, pick.
        ui.Press("tab");
        ui.Press("tab");
        ui.Expect("Always use for txt files check box not checked");
        ui.Press("space");
        ui.Press("shift+tab");
        ui.Press("shift+tab");
        ui.Press("enter");

        var saved = ui.Shell.Router.OverrideFor("txt");
        Assert.NotNull(saved);
        Assert.Equal(OpenerKind.External, saved!.Kind);
        Assert.Equal(TestPaths.Native(@"C:\notepad.exe"), saved.Exe);
        Assert.Null(ui.Shell.Router.FileOverrideFor(TestPaths.Native(@"C:\notes.txt")));
    }

    [Fact]
    public void RememberForThisFileWritesAFileOverrideOnly()
    {
        var (ui, opener) = Setup();
        using var _ui = ui;
        var hosted = ui.Spawn("Editor")!;

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\notes.txt"), isDirectory: false);
        ui.Press("down"); // Notepad
        ui.Press("tab");
        ui.Expect("Always use for this file check box not checked");
        ui.Press("space");
        ui.Press("shift+tab");
        ui.Press("enter");

        var saved = ui.Shell.Router.FileOverrideFor(TestPaths.Native(@"C:\notes.txt"));
        Assert.Equal(OpenerKind.External, saved!.Kind);
        Assert.Equal(TestPaths.Native(@"C:\notepad.exe"), saved.Exe);
        Assert.Null(ui.Shell.Router.OverrideFor("txt"));

        // This file goes to Notepad; another txt still takes the ladder.
        opener.Calls.Clear();
        ui.Shell.OpenPath(TestPaths.Native(@"C:\NOTES.TXT"), isDirectory: false);
        Assert.Equal(new[] { TestPaths.Native(@"exe:C:\notepad.exe:C:\NOTES.TXT") }, opener.Calls);
        Assert.Equal(new OpenRoute.Internal("Editor"),
            ui.Shell.Router.Resolve(TestPaths.Native(@"C:\other.txt"), isDirectory: false));
    }

    private static readonly ProgramDefinition AnyFileEditor = new()
    {
        Name = "Editor",
        Capabilities = new Capability[]
        {
            new Capability.OpensFiles("txt"),
            new Capability.OpensAnyFile(),
        },
        Build = context => _ = new ListBox(context.App, "Editor list", Array.Empty<string>()),
    };

    private static readonly ProgramDefinition Player = new()
    {
        Name = "Media Player",
        Capabilities = new Capability[] { new Capability.OpensFiles("mp3") },
        Build = context => _ = new ListBox(context.App, "Playlist", Array.Empty<string>()),
    };

    [Fact]
    public void AProgramThatOpensAnythingComesBelowEveryClaimant()
    {
        using var ui = new ShellTestUi(new HandlerOpener(), AnyFileEditor, Player);
        var hosted = ui.Spawn("Editor")!;
        ui.Drain();

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\song.mp3"), isDirectory: false);
        ui.Expect("list Media Player, internal 1 of 5");
        ui.Press("down");
        ui.Press("down");
        ui.Press("down");
        ui.Expect("Editor, internal 4 of 5");
    }

    [Fact]
    public void AProgramThatOpensAnythingIsListedOnceForItsOwnTypes()
    {
        using var ui = new ShellTestUi(new HandlerOpener(), AnyFileEditor, Player);
        var hosted = ui.Spawn("Editor")!;
        ui.Drain();

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\notes.txt"), isDirectory: false);
        ui.Expect("list Editor, internal 1 of 4");
    }

    [Fact]
    public void AFileWithNoExtensionOffersWhatOpensAnything()
    {
        var opener = new HandlerOpener();
        using var ui = new ShellTestUi(opener, AnyFileEditor, Player);
        var hosted = ui.Spawn("Editor")!;
        ui.Drain();

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\src\Makefile"), isDirectory: false);
        ui.Expect("list Editor, internal 1 of 2");
        // Enter alone still finds nobody: the fallback is never routed.
        Assert.Null(ui.Shell.Router.Resolve(TestPaths.Native(@"C:\src\Makefile"), isDirectory: false));
    }

    [Fact]
    public void FoldersListOnlyFolderOpeners()
    {
        var explorer = new ProgramDefinition
        {
            Name = "Explorer",
            Capabilities = new Capability[] { new Capability.OpensFolders() },
            Build = context => _ = new ListBox(context.App, "Files", Array.Empty<string>()),
        };
        var opener = new HandlerOpener();
        using var ui = new ShellTestUi(opener, Editor, explorer);
        var hosted = ui.Spawn("Editor")!;

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\Users"), isDirectory: true);
        ui.Input(InputKind.SpeakFocus);
        ui.Expect("list Explorer, internal 1 of 1");
    }

    private static readonly ProgramDefinition RemoteExplorer = new()
    {
        Name = "Explorer",
        Capabilities = new Capability[] { new Capability.OpensFolders(Priority: 1) { Remote = true } },
        Build = context => _ = new ListBox(context.App, "Files", Array.Empty<string>()),
    };

    private static readonly ProgramDefinition LocalTerminal = new()
    {
        Name = "Terminal",
        Capabilities = new Capability[] { new Capability.OpensFolders(Priority: -1) },
        Build = context => _ = new ListBox(context.App, "Console", Array.Empty<string>()),
    };

    [Fact]
    public void RememberForThisFolderWritesAFolderOverride()
    {
        using var ui = new ShellTestUi(new HandlerOpener(), Editor, RemoteExplorer, LocalTerminal);
        var hosted = ui.Spawn("Editor")!;

        OpenWithDialog.Push(hosted.App, ui.Shell, TestPaths.Native(@"C:\src"), isDirectory: true);
        ui.Press("down");
        ui.Expect("Terminal, internal 2 of 2");
        ui.Press("tab");
        ui.Expect("Always use for this folder check box not checked");
        ui.Press("space");
        ui.Press("shift+tab");
        ui.Press("enter");

        Assert.Equal("Terminal", ui.Shell.Router.FolderOverrideFor(TestPaths.Native(@"C:\src"))!.Program);
        Assert.Equal(new OpenRoute.Internal("Terminal"),
            ui.Shell.Router.Resolve(TestPaths.Native(@"C:\SRC"), isDirectory: true));
        Assert.Equal(new OpenRoute.Internal("Explorer"),
            ui.Shell.Router.Resolve(TestPaths.Native(@"C:\other"), isDirectory: true));
    }

    [Fact]
    public void ARemoteFolderListsOnlyProgramsThatCanListIt()
    {
        using var ui = new ShellTestUi(new HandlerOpener(), Editor, RemoteExplorer, LocalTerminal);
        var hosted = ui.Spawn("Editor")!;

        OpenWithDialog.Push(hosted.App, ui.Shell, "nas:/music", isDirectory: true);
        ui.Input(InputKind.SpeakFocus);
        ui.Expect("list Explorer, internal 1 of 1");
    }

    [Fact]
    public void ARemoteFolderRoutedToALocalOnlyProgramIsRefused()
    {
        using var ui = new ShellTestUi(new HandlerOpener(), Editor, RemoteExplorer, LocalTerminal);
        ui.Spawn("Editor");
        ui.Drain();

        Assert.False(ui.Shell.OpenVia(new OpenRoute.Internal("Terminal"), "nas:/music", isDir: true));
        ui.Expect("Terminal cannot open folders on a remote drive");
        Assert.DoesNotContain(ui.Shell.Host.Apps, app => app.Name.Contains("Terminal"));
    }
}
