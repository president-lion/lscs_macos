using Lightspeed.Core;
using Lightspeed.Files;
using Srui;
using Srui.Testing;
using Xunit;

namespace Lightspeed.Tests;

/// <summary>The drive layer (the repository CLAUDE.md, section 5):
/// path syntax, the blocking gate, and the transfers' continuation,
/// dialog, cancel, and error conventions.</summary>
public sealed class DrivesTests : IDisposable
{
    private readonly IndexSandbox _sandbox = new();
    private readonly FakeDrive _remote = new("nas");

    public DrivesTests()
    {
        _sandbox.Drives.LocalDrivesForTest = () => new[] { new LocalDrive("C", "Windows") };
        _sandbox.Drives.Add(_remote);
        _remote.Folder("albums");
        _remote.File("readme.txt", "hello");
        _sandbox.File("local.txt", "local");
    }

    public void Dispose() => _sandbox.Dispose();

    private Drives Drives => _sandbox.Drives;

    // -- Paths --

    [Fact]
    public void ADriveIsTheNameBeforeTheColonAndOneLetterIsLocal()
    {
        Assert.Equal("C", Drives.DriveName(@"C:\music\a.mp3"));
        Assert.Equal("nas", Drives.DriveName("nas:/music/a.mp3"));
        Assert.Null(Drives.DriveName(@"music\a.mp3"));
        Assert.True(Drives.IsLocal(@"C:\music"));
        Assert.True(Drives.IsLocal(@"music\a.mp3"));
        Assert.False(Drives.IsLocal("nas:/music"));
        Assert.Equal(@"C:\", Drives.Root(@"C:\music\a.mp3"));
        Assert.Equal("nas:/", Drives.Root("nas:/music/a.mp3"));
    }

    [Fact]
    public void ParentIsNullAtARootOnEitherKindOfDrive()
    {
        // Drive letters are Windows' (MacPathsAreLocalUnderOneRoot).
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Equal(@"C:\music", Drives.Parent(@"C:\music\a.mp3"));
        Assert.Equal(@"C:\", Drives.Parent(@"C:\music"));
        Assert.Null(Drives.Parent(@"C:\"));
        Assert.Equal("nas:/music", Drives.Parent("nas:/music/a.mp3"));
        Assert.Equal("nas:/", Drives.Parent("nas:/music"));
        Assert.Null(Drives.Parent("nas:/"));
        Assert.Null(Drives.Parent("nas:"));
    }

    [Fact]
    public void NormalizeKeepsARootsSeparatorAndDisplayNameSpeaksADriveByName()
    {
        // Drive letters are Windows' (MacPathsAreLocalUnderOneRoot).
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Equal(@"C:\", Drives.Normalize(@"C:\"));
        Assert.Equal(@"C:\music", Drives.Normalize(@"C:\music\"));
        Assert.Equal("nas:/", Drives.Normalize("nas:/"));
        Assert.Equal("nas:/music", Drives.Normalize("nas:/music/"));
        Assert.Equal("nas", Drives.DisplayName("nas:/"));
        Assert.Equal("music", Drives.DisplayName("nas:/music"));
        Assert.Equal("music", Drives.DisplayName(@"C:\music\"));
        Assert.Equal("nas:/music/a.mp3", Drives.Combine("nas:/music", "a.mp3"));
        Assert.Equal(@"C:\music\a.mp3", Drives.Combine(@"C:\music", "a.mp3"));
        Assert.True(Drives.SameDrive(@"C:\a", @"D:\b"));
        Assert.False(Drives.SameDrive(@"C:\a", "nas:/b"));
        Assert.True(Drives.SameDrive("nas:/a", "nas:/b"));
    }

    // -- The gate --

    [Fact]
    public void TheRegistryListsLocalsThenRemotesAndRefusesAnUnknownName()
    {
        Assert.Equal(new[] { "C:, Windows", "nas" }, Drives.All.Select(d => d.Label));
        var e = Assert.Throws<DriveException>(() => Drives.List("other:/"));
        Assert.Equal("No drive named other", e.Message);
    }

    [Fact]
    public void MetadataCallsBlockAndFoldFailuresIntoOneSpeakableException()
    {
        Assert.Equal(new[] { "albums", "readme.txt" },
            Drives.List("nas:/").Select(e => e.Name));
        Assert.Equal(5, Drives.Stat("nas:/readme.txt")?.Size);
        Assert.True(Drives.IsDirectory("nas:/albums"));
        Assert.False(Drives.Exists("nas:/missing"));
        var e = Assert.Throws<DriveException>(() => Drives.List("nas:/missing"));
        Assert.Equal("Not found", e.Message);
        // The local drive folds the same way.
        var local = Assert.Throws<DriveException>(() => Drives.List(_sandbox.Path("missing")));
        Assert.Equal("Not found", local.Message);
    }

    [Fact]
    public void ARemoteThatDoesNotAnswerFailsAtTheTimeout()
    {
        _remote.TimeoutMs = 100;
        _remote.Hold();
        try
        {
            var e = Assert.Throws<DriveException>(() => Drives.List("nas:/"));
            Assert.Equal("nas did not answer in time", e.Message);
        }
        finally
        {
            _remote.Release();
        }
    }

    // -- Transfers --

    [Fact]
    public void ALocalReadDeliversInsideTheCall()
    {
        using var ui = new TestApp();
        Outcome<byte[]>? outcome = null;
        Drives.For(ui.App).Read(_sandbox.Path("local.txt"), o => outcome = o);
        Assert.True(outcome!.Completed);
        Assert.False(outcome.Deferred);
        Assert.Equal("local", System.Text.Encoding.UTF8.GetString(outcome.Value));
    }

    [Fact]
    public void AQuickRemoteReadDeliversInsideTheCallWithNoDialog()
    {
        using var ui = new TestApp();
        Outcome<byte[]>? outcome = null;
        ui.Drain();
        Drives.For(ui.App).Read("nas:/readme.txt", o => outcome = o);
        // Within the budget: the app thread waited, and the result is
        // here before the call returned - the caller's tick.
        Assert.True(outcome!.Completed);
        Assert.False(outcome.Deferred);
        ui.ExpectNoSpeech();
        Assert.Equal("hello", System.Text.Encoding.UTF8.GetString(outcome.Value));
    }

    [Fact]
    public void ASlowRemoteReadGetsAProgressDialogThatEscapeCancels()
    {
        using var ui = new TestApp();
        _remote.Hold();
        Outcome<byte[]>? outcome = null;
        ui.Drain();
        // The call waits out the budget, then opens the dialog before
        // returning.
        Drives.For(ui.App).Read("nas:/readme.txt", o => outcome = o);
        Assert.Null(outcome);
        ui.Expect("Downloading readme.txt Cancel button");

        ui.Press("escape");
        ui.ExpectNoSpeech();
        ui.Until(() => outcome is not null, "the cancel to land");
        Assert.True(outcome!.Cancelled);
        Assert.False(outcome.Completed);
        _remote.Release();
    }

    [Fact]
    public void WorkWithNoBudgetOpensItsDialogInsideTheCall()
    {
        using var ui = new TestApp();
        using var gate = new ManualResetEventSlim(false);
        Outcome<bool>? outcome = null;
        // From inside a handler, as a confirmation's Yes would call it:
        // the dialog is up before the call returns, so the caller's own
        // dialog closes under it and nothing beneath is re-read.
        ui.Drain();
        Drives.For(ui.App).Background("Downloading rclone", (_, token) =>
        {
            gate.Wait(token);
            return true;
        }, o => outcome = o, dialogAfterMs: 0);
        Assert.NotNull(ui.App.FocusedWidget);
        ui.Expect("Downloading rclone Cancel button");
        gate.Set();
        ui.Until(() => outcome is not null, "the work to land");
        Assert.True(outcome!.Completed);
        Assert.True(outcome.Deferred);
    }

    [Fact]
    public void TheShellFetchesARemoteFileBeforeTheProgramSpawnsSoOnlyTheDocumentIsRead()
    {
        using var ui = new ShellTestUi(null, Drives, Editor.EditorProgram.Create(_sandbox.Index));
        ui.Spawn("Editor"); // something to be active
        ui.Drain();
        // The fetch makes the budget, so the spawn happens inside this
        // call - the caller's tick.
        Assert.True(ui.Shell.OpenPath("nas:/readme.txt", isDirectory: false));
        Assert.Equal("readme.txt, Editor", ui.Shell.Active?.Name);
        // One batch: the spawn's focus read, of the loaded document.
        // No empty box first, no re-read after.
        ui.Expect("edit multi line hello");
        // The program's read took the shell's bytes, not a second
        // read, and a document never lands in the cache.
        Assert.Single(_remote.Calls, c => c.StartsWith("read:"));
        Assert.DoesNotContain(_remote.Calls, c => c.StartsWith("download:"));
        Assert.True(!Directory.Exists(Drives.CacheDirectory)
            || !Directory.EnumerateFiles(Drives.CacheDirectory).Any());
    }

    [Fact]
    public void ARemotePathThatIsGoneSaysSoInsteadOfBeingRoutedAsAFile()
    {
        // A learned or recent folder whose remote has lost it: no
        // extension, so as a file it would be "No program can open".
        using var ui = new ShellTestUi(null, Drives, Editor.EditorProgram.Create(_sandbox.Index));
        ui.Spawn("Editor");
        ui.Drain();

        Assert.False(ui.Shell.OpenPath("nas:/gone"));

        ui.Expect("Not found OK button alt o");
    }

    [Fact]
    public void AProgramOnOrdinaryFileApisIsNotHandedARemoteFile()
    {
        // The default claim: System.IO, where nas:/ names nothing. The
        // shell refuses in the program's name and fetches nothing.
        var plain = new ProgramDefinition
        {
            Name = "Plain",
            Capabilities = new Capability[] { new Capability.OpensFiles("txt") },
            Build = TestPrograms.Program("Plain").Build,
        };
        using var ui = new ShellTestUi(null, Drives, plain);
        ui.Spawn("Plain");
        ui.Drain();

        Assert.False(ui.Shell.OpenPath("nas:/readme.txt", isDirectory: false));

        ui.Expect("Plain cannot open files on a remote drive");
        Assert.DoesNotContain(_remote.Calls, c => c.StartsWith("read:") || c.StartsWith("download:"));
    }

    [Fact]
    public void AFailedTransferShowsTheErrorDialogBeforeTheCallback()
    {
        using var ui = new TestApp();
        Outcome<byte[]>? outcome = null;
        ui.Drain();
        Drives.For(ui.App).Read("nas:/missing.txt", o => outcome = o);
        Assert.NotNull(outcome);
        ui.Expect("Not found OK button alt o");
        Assert.False(outcome!.Completed);
        Assert.False(outcome.Cancelled);
        Assert.Equal("Not found", outcome.Message);
    }

    [Fact]
    public void MaterializeReturnsALocalPathAsItIsAndCachesARemoteFileOnce()
    {
        using var ui = new TestApp();
        var local = _sandbox.Path("local.txt");
        Outcome<string>? outcome = null;
        Drives.For(ui.App).Materialize(local, o => outcome = o);
        ui.Drain();
        Assert.Equal(local, outcome!.Value);

        outcome = null;
        Drives.For(ui.App).Materialize("nas:/readme.txt", o => outcome = o);
        ui.Until(() => outcome is not null, "the fetch to land");
        var cached = outcome!.Value;
        Assert.StartsWith(Drives.CacheDirectory, cached);
        Assert.EndsWith(".txt", cached);
        Assert.Equal("hello", File.ReadAllText(cached));
        Assert.Single(_remote.Calls, c => c.StartsWith("download:"));

        outcome = null;
        Drives.For(ui.App).Materialize("nas:/readme.txt", o => outcome = o);
        ui.Until(() => outcome is not null, "the second fetch to land");
        Assert.Equal(cached, outcome!.Value);
        // The second ask was answered from the cache.
        Assert.Single(_remote.Calls, c => c.StartsWith("download:"));
    }

    [Fact]
    public void CopyAcrossDrivesStagesThroughALocalFileAndMoveDeletesTheSource()
    {
        using var ui = new TestApp();
        var transfers = Drives.For(ui.App);
        Outcome<string>? outcome = null;
        transfers.Copy(_sandbox.Path("local.txt"), "nas:/local.txt", o => outcome = o);
        ui.Until(() => outcome is not null, "the copy to land");
        Assert.True(outcome!.Completed);
        Assert.Equal("local", System.Text.Encoding.UTF8.GetString(_remote.Contents("local.txt")!));

        outcome = null;
        transfers.Move("nas:/albums", _sandbox.Path("albums"), o => outcome = o);
        ui.Until(() => outcome is not null, "the move to land");
        Assert.True(outcome!.Completed);
        Assert.True(Directory.Exists(_sandbox.Path("albums")));
        Assert.False(_remote.Has("albums"));
    }

    // -- Through the pane --

    [Fact]
    public void ThePaneBrowsesARemoteAndPastesAcrossDrives()
    {
        using var ui = new TestApp();
        var pane = new DirectoryPane(ui.App, _sandbox.Index, "nas:/")
        {
            EnterOnFolder = FolderActivation.Descend,
            Clipboard = new FileClipboard(),
        };
        pane.Focus();
        ui.Drain();
        Assert.Equal(new[] { "albums", "readme.txt" }, pane.Items.Select(e => e.Name));

        ui.Press("down"); // readme.txt
        ui.Press("ctrl+c");
        ui.Expect("Copied readme.txt");
        // The sandbox is the other drive.
        pane.NavigateTo(_sandbox.Root);
        ui.Drain();
        // Within the budget, so the paste completes in the key's own
        // tick: the outcome, then the cursor landing on the pasted copy.
        ui.Press("ctrl+v");
        ui.Expect("Pasted 1", "readme.txt 2 of 2");
        Assert.Equal("hello", File.ReadAllText(_sandbox.Path("readme.txt")));

        // Back on the remote, a new folder and a rename go through the
        // blocking gate.
        pane.NavigateTo("nas:/");
        ui.Drain();
        Assert.True(pane.TryCreateFolder("new", out _));
        Assert.True(_remote.Has("new"));
        ui.Press("up"); // top of the listing: albums
        ui.Drain();
        Assert.Equal("albums", pane.SelectedItem?.Name);
        Assert.True(pane.TryRename("records", out _));
        Assert.True(_remote.Has("records"));
        Assert.False(_remote.Has("albums"));
    }

    // -- Through the editor --

    [Fact]
    public void TheEditorOpensAndSavesARemoteDocument()
    {
        using var ui = new ShellTestUi(null, Drives, Editor.EditorProgram.Create(_sandbox.Index));
        var hosted = ui.Spawn("Editor", argument: "nas:/readme.txt")!;
        // The load made the budget, so the spawn's own read is of the
        // document.
        Assert.Equal("readme.txt, Editor", hosted.Name);
        ui.Expect("readme.txt, Editor", "edit multi line hello");

        ui.Press("end");
        ui.Type("!");
        ui.Press("ctrl+s");
        ui.Expect("Saved readme.txt");
        Assert.Equal("hello!", System.Text.Encoding.UTF8.GetString(_remote.Contents("readme.txt")!));
    }

    [Fact]
    public void MacPathsAreLocalUnderOneRoot()
    {
        if (OperatingSystem.IsWindows())
            return;
        Assert.Null(Drives.DriveName("/Users/me/a.mp3"));
        Assert.True(Drives.IsLocal("/Users/me/a.mp3"));
        Assert.Null(Drives.DriveName("/Users/me/a:b.mp3"));
        Assert.Equal("/", Drives.Root("/Users/me/a.mp3"));
        Assert.Equal("/Users/me", Drives.Parent("/Users/me/a.mp3"));
        Assert.Equal("/", Drives.Parent("/Users"));
        Assert.Null(Drives.Parent("/"));
        Assert.Equal("/", Drives.Normalize("/"));
        Assert.Equal("/Users/me", Drives.Normalize("/Users/me/"));
        Assert.Equal("me", Drives.DisplayName("/Users/me/"));
        Assert.Equal("/Users/me/a.mp3", Drives.Combine("/Users/me", "a.mp3"));
        Assert.False(Drives.SameDrive("/Users/me", "nas:/b"));
        Assert.Equal("nas:/music", Drives.Parent("nas:/music/a.mp3"));
    }
}
