using Lightspeed.Core;
using Lightspeed.Explorer;
using Srui;
using Xunit;

namespace Lightspeed.Tests;

public sealed class ExplorerProgramTests : IDisposable
{
    private readonly IndexSandbox _sandbox = new();
    private string Root => _sandbox.Root;

    public ExplorerProgramTests()
    {
        _sandbox.Folder("docs");
        _sandbox.File("notes.txt", "x");
    }

    public void Dispose() => _sandbox.Dispose();

    private static ProgramDefinition Editor(Action<object?> onSpawn) => new()
    {
        Name = "Editor",
        Capabilities = new Capability[] { new Capability.OpensFiles("txt") },
        Build = context =>
        {
            onSpawn(context.Argument);
            _ = new ListBox(context.App, "Editor list", Array.Empty<string>());
        },
    };

    [Fact]
    public void LaunchArgumentWinsAndActivatedFilesRouteThroughTheShell()
    {
        object? editorArgument = null;
        using var ui = new ShellTestUi(
            ExplorerProgram.Create(_sandbox.Index), Editor(arg => editorArgument = arg));
        ui.Spawn("Explorer", argument: Root);

        // docs first, notes.txt second.
        ui.Press("down");
        ui.Press("enter");

        Assert.Equal(_sandbox.Path("notes.txt"), editorArgument);
        Assert.True(ui.Shell.InstancesOf("Editor").Single().IsActive);
        Assert.Equal(_sandbox.Path("notes.txt"), ui.Shell.Recency.RecentPaths[0].Path);
    }

    /// <summary>On a Mac, Enter on an application bundle runs it, as
    /// the Finder does; Right still goes inside.</summary>
    [Fact]
    public void OnAMacEnterOnAnAppRunsIt()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        _sandbox.Folder("Calculator.app");
        var opener = new FakeOpener();
        using var ui = new ShellTestUi(opener, ExplorerProgram.Create(_sandbox.Index));
        ui.Spawn("Explorer", argument: Root);
        // Calculator.app, docs, notes.txt.
        ui.Press("enter");
        Assert.Equal(new[] { $"default:{_sandbox.Path("Calculator.app")}" }, opener.Calls);
    }

    [Fact]
    public void ARemoteFolderOpenedFromAnywhereIsWhereExplorerStarts()
    {
        // Directory.Exists says no to every remote path, which used to
        // send this to Documents with the listing already fetched.
        var remote = new FakeDrive("nas");
        remote.Folder("albums");
        remote.File("albums/track.ogg", "x");
        _sandbox.Drives.Add(remote);
        using var ui = new ShellTestUi(null, _sandbox.Drives, ExplorerProgram.Create(_sandbox.Index));
        ui.Spawn("Explorer", argument: Root);
        ui.Drain();

        Assert.True(ui.Shell.OpenPath("nas:/albums"));

        ui.Expect("albums list track.ogg 1 of 1");
    }

    [Fact]
    public void FolderChangesPersistAndTouchRecency()
    {
        using var ui = new ShellTestUi(ExplorerProgram.Create(_sandbox.Index));
        ui.Spawn("Explorer", argument: Root);

        ui.Press("enter"); // into docs

        Assert.Equal(_sandbox.Path("docs"), ui.Shell.Recency.RecentPaths[0].Path);
        var saved = ui.Shell.Settings.Get(
            "explorer", ExplorerJsonContext.Default.ExplorerSettings);
        Assert.Equal(_sandbox.Path("docs"), saved.LastFolder);
    }

    [Fact]
    public void NextLaunchStartsInThePersistedFolder()
    {
        using var ui = new ShellTestUi(ExplorerProgram.Create(_sandbox.Index));
        ui.Shell.Settings.Replace("explorer",
            new ExplorerSettings { LastFolder = _sandbox.Path("docs") },
            ExplorerJsonContext.Default.ExplorerSettings);

        ui.Spawn("Explorer");
        // The task is named for the folder it shows, and so is the
        // pane, which the spoken task name has just covered.
        ui.Expect("docs, Explorer", "list empty");

        ui.Press("left"); // ascend: proves we started in docs
        ui.Expect($"{Path.GetFileName(Root)} docs 1 of 2");
    }

    [Fact]
    public void TheTaskNameFollowsTheFolder()
    {
        using var ui = new ShellTestUi(ExplorerProgram.Create(_sandbox.Index));
        var explorer = ui.Spawn("Explorer", argument: Root)!;
        Assert.Equal($"{Path.GetFileName(Root)}, Explorer", explorer.Name);

        ui.Press("enter"); // into docs
        Assert.Equal("docs, Explorer", explorer.Name);
    }

    [Fact]
    public void ASwitchThatSpokeTheTaskNameDoesNotRepeatItAsThePanes()
    {
        using var ui = new ShellTestUi(
            ExplorerProgram.Create(_sandbox.Index), TestPrograms.Program("Other"));
        var explorer = ui.Spawn("Explorer", argument: _sandbox.Path("docs"))!;
        ui.Spawn("Other");

        ui.Press("ctrl+tab");
        ui.Expect("docs, Explorer", "list empty");

        // A task-list pick read the name off the list.
        ui.Spawn("Other");
        ui.Drain();
        ui.Shell.Activate(explorer, SwitchAnnouncement.FocusOnly);
        ui.Expect("list empty");

        // Inside the program the pane still says where it is.
        ui.Press("left");
        ui.Expect($"{Path.GetFileName(Root)} docs 1 of 2");
    }

    [Fact]
    public void ASpawnThatDidNotSayTheFolderReadsThePaneInFull()
    {
        using var ui = new ShellTestUi(ExplorerProgram.Create(_sandbox.Index));

        // Home's programs list: the name the user chose was "Explorer".
        ui.Spawn("Explorer", argument: _sandbox.Path("docs"), SwitchAnnouncement.FocusOnly);
        ui.Expect("docs list empty");
    }

    [Fact]
    public void ShiftEnterOpensTheChooser()
    {
        using var ui = new ShellTestUi(ExplorerProgram.Create(_sandbox.Index));
        ui.Spawn("Explorer", argument: Root);

        ui.Press("shift+enter"); // on docs (a folder)
        // No folder-opening programs besides Explorer itself.
        ui.Expect("list Explorer, internal 1 of 1");
    }
}
