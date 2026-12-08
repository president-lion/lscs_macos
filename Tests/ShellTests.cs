using Lightspeed.Testing;
using Lightspeed.Core;
using Srui;
using Xunit;

namespace Lightspeed.Tests;

public sealed class ShellTests
{
    /// <summary>A one-list program with a capability or a flag on it;
    /// the bare kind is <see cref="TestPrograms.Program"/>.</summary>
    private static ProgramDefinition Simple(string name, Action<ProgramContext>? build = null,
        bool singleInstance = false, Capability[]? capabilities = null) => new()
    {
        Name = name,
        SingleInstance = singleInstance,
        Capabilities = capabilities ?? Array.Empty<Capability>(),
        Build = build ?? TestPrograms.Program(name).Build,
    };

    [Fact]
    public void DuplicateSettingsKeysAreRefusedAtConstruction()
    {
        var first = new ProgramDefinition
            { Name = "A", SettingsKey = "notes", Build = _ => { } };
        var second = new ProgramDefinition
            { Name = "B", SettingsKey = "Notes", Build = _ => { } };
        Assert.Throws<ArgumentException>(() => new ShellTestUi(first, second));
    }

    // "audio" and "index" belong to the shared device and to
    // IndexSubscriptions; neither is declared by a program, so only
    // this list stops one quietly sharing the document.
    [Theory]
    [InlineData("recency")]
    [InlineData("learned")]
    [InlineData("routing")]
    [InlineData("bindings")]
    [InlineData("audio")]
    [InlineData("index")]
    public void ReservedSettingsKeysAreRefusedAtConstruction(string key)
    {
        var program = new ProgramDefinition
            { Name = "A", SettingsKey = key, Build = _ => { } };
        Assert.Throws<ArgumentException>(() => new ShellTestUi(program));
    }

    [Fact]
    public void SpawnBuildsActivatesAndAnnounces()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Editor"));
        var hosted = ui.Spawn("Editor")!;

        Assert.True(hosted.IsActive);
        Assert.Same(ui.Shell.DefinitionOf(hosted), ui.Shell.Definitions[0]);
        ui.Expect("Editor", "Editor list list empty");
    }

    [Fact]
    public void SpawnUnknownProgramThrows()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Editor"));
        Assert.Throws<ArgumentException>(() => ui.Shell.Spawn("Nope"));
    }

    [Fact]
    public void EachSpawnOfAMultiInstanceProgramIsANewApp()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Editor"));
        var first = ui.Spawn("Editor")!;
        var second = ui.Spawn("Editor")!;

        Assert.NotSame(first, second);
        Assert.Equal(2, ui.Shell.InstancesOf("Editor").Count());
    }

    [Fact]
    public void SingleInstanceSpawnReactivatesAndDeliversTheArgument()
    {
        var received = new List<object>();
        var definition = Simple("Player", singleInstance: true);
        using var ui = new ShellTestUi(definition, TestPrograms.Program("Editor"));

        var first = ui.Spawn("Player")!;
        first.MessageReceived += received.Add;
        ui.Spawn("Editor");

        var again = ui.Spawn("Player", argument: "some playlist")!;
        ui.Expect("Player", "Player list list empty");

        Assert.Same(first, again);
        Assert.True(first.IsActive);
        Assert.Single(ui.Shell.InstancesOf("Player"));
        Assert.Equal(new object[] { "some playlist" }, received);
    }

    [Fact]
    public void ClosedInstancesLeaveTheRegistry()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Editor"));
        var hosted = ui.Spawn("Editor")!;
        hosted.Close();

        Assert.Empty(ui.Shell.InstancesOf("Editor"));
        Assert.Null(ui.Shell.DefinitionOf(hosted));
    }

    [Fact]
    public void OpenPathSpawnsTheClaimingProgramWithThePath()
    {
        object? argument = null;
        var definition = Simple("Editor",
            build: context => argument = context.Argument,
            capabilities: new Capability[] { new Capability.OpensFiles("txt") });
        using var ui = new ShellTestUi(definition);

        ui.Shell.OpenPath(TestPaths.Native(@"C:\notes.txt"), isDirectory: false);

        Assert.Equal(TestPaths.Native(@"C:\notes.txt"), argument);
        Assert.Single(ui.Shell.InstancesOf("Editor"));
        Assert.Equal(TestPaths.Native(@"C:\notes.txt"), ui.Shell.Recency.RecentPaths[0].Path);
    }

    [Fact]
    public void OpenPathLeavesRecencyToTheChooserWhenNothingClaimsThePath()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Editor"));
        string? offered = null;
        ui.Shell.OpenWithChooser = (path, _) => offered = path;

        Assert.False(ui.Shell.OpenPath(TestPaths.Native(@"C:\mystery.xyz"), isDirectory: false));

        Assert.Equal(TestPaths.Native(@"C:\mystery.xyz"), offered);
        Assert.Empty(ui.Shell.Recency.RecentPaths);
    }

    [Fact]
    public void OpenPathAnnouncesFocusButNotTheProgramName()
    {
        var definition = Simple("Editor",
            capabilities: new Capability[] { new Capability.OpensFiles("txt") });
        using var ui = new ShellTestUi(definition);

        ui.Shell.OpenPath(TestPaths.Native(@"C:\notes.txt"), isDirectory: false);

        ui.Expect("Editor list list empty");
    }

    [Fact]
    public void OpenPathRoutesExternalOverridesThroughTheOpener()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Editor"));
        ui.Shell.Router.SetOverride("pdf",
            new SavedOpener { Kind = OpenerKind.External, Exe = TestPaths.Native(@"C:\reader.exe") });

        ui.Shell.OpenPath(TestPaths.Native(@"C:\doc.pdf"), isDirectory: false);

        Assert.Equal(new[] { TestPaths.Native(@"exe:C:\reader.exe:C:\doc.pdf") }, ui.Opener.Calls);
    }

    [Fact]
    public void OpenPathRunsExecutables()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Editor"));
        ui.Shell.OpenPath(TestPaths.Native(@"C:\tools\thing.exe"), isDirectory: false);

        Assert.Equal(new[] { TestPaths.Native(@"default:C:\tools\thing.exe") }, ui.Opener.Calls);
    }

    [Fact]
    public void OpenPathAnnouncesWhenNothingClaimsThePath()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Editor"));
        ui.Spawn("Editor");

        ui.Drain();
        ui.Shell.OpenPath(TestPaths.Native(@"C:\data.xyz"), isDirectory: false);

        ui.Expect("No program can open data.xyz");
        Assert.Empty(ui.Opener.Calls);
    }

    [Fact]
    public void CloseComboClosesTheActiveApp()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Home"), TestPrograms.Program("Editor"));
        var home = ui.Spawn("Home")!;
        var editor = ui.Spawn("Editor")!;

        Assert.True(ui.Press("ctrl+w"));
        ui.Tick();

        Assert.True(editor.IsClosed);
        Assert.True(home.IsActive);
    }

    [Fact]
    public void CloseComboRefusesANonClosableProgramAloud()
    {
        var home = new ProgramDefinition
        {
            Name = "Home",
            Closable = false,
            Build = context => _ = new ListBox(context.App, "Programs", Array.Empty<string>()),
        };
        using var ui = new ShellTestUi(home);
        var hosted = ui.Spawn("Home")!;

        Assert.True(ui.Press("ctrl+w"));
        ui.Expect("Home cannot be closed");
        ui.Tick();

        Assert.False(hosted.IsClosed);
    }

    [Fact]
    public void HomeComboJumpsHome()
    {
        using var ui = new ShellTestUi(Simple("Home", singleInstance: true), TestPrograms.Program("Editor"));
        ui.Shell.HomeProgram = "Home";
        var home = ui.Spawn("Home")!;
        ui.Spawn("Editor");

        Assert.True(ui.Press("ctrl+shift+h"));
        ui.Expect("Home", "Home list list empty");

        Assert.True(home.IsActive);
        Assert.Single(ui.Shell.InstancesOf("Home"));
    }

    [Fact]
    public void CtrlTabSkipsHome()
    {
        using var ui = new ShellTestUi(
            Simple("Home", singleInstance: true), TestPrograms.Program("Editor"), TestPrograms.Program("Player"));
        ui.Shell.HomeProgram = "Home";
        ui.Spawn("Home");
        var editor = ui.Spawn("Editor")!;
        var player = ui.Spawn("Player")!;

        // Player is active; the cycle runs Editor, then back to
        // Player, never landing on Home.
        Assert.True(ui.Press("ctrl+tab"));
        ui.Expect("Editor", "Editor list list empty");
        Assert.True(editor.IsActive);
        Assert.True(ui.Press("ctrl+tab"));
        ui.Expect("Player", "Player list list empty");
        Assert.True(player.IsActive);

        // From Home itself, the cycle leaves for the program last
        // used: Player, which Go Here left.
        Assert.True(ui.Press("ctrl+shift+h"));
        Assert.True(ui.Press("ctrl+tab"));
        ui.Expect("Player", "Player list list empty");
        Assert.True(player.IsActive);
    }

    [Fact]
    public void CtrlTabInHomeAloneIsSilent()
    {
        using var ui = new ShellTestUi(Simple("Home", singleInstance: true));
        ui.Shell.HomeProgram = "Home";
        var home = ui.Spawn("Home")!;

        // Consumed, but with no program open there is nowhere to go:
        // nothing is spoken and Home stays active.
        Assert.True(ui.Press("ctrl+tab"));
        ui.ExpectNoSpeech();
        Assert.True(ui.Press("ctrl+shift+tab"));
        ui.ExpectNoSpeech();
        Assert.True(home.IsActive);
    }

    [Fact]
    public void AProgramWhoseFactoryThrowsIsRefusedAndTheShellSurvives()
    {
        using var ui = new ShellTestUi(
            TestPrograms.Program("Home"),
            Simple("Bad", build: _ => throw new InvalidOperationException("no disk")));
        ui.Spawn("Home");

        Assert.Null(ui.Spawn("Bad"));

        // Nothing half-registered for the palette, Go Here, or the task
        // list to find, and the user is told where they still are.
        Assert.Empty(ui.Shell.InstancesOf("Bad"));
        ui.Expect("Bad failed to start: no disk");
        Assert.True(ui.Shell.InstancesOf("Home").Single().IsActive);
    }

    [Fact]
    public void AFailedSpawnLeavesTheHostWithoutTheApp()
    {
        using var ui = new ShellTestUi(
            Simple("Bad", build: _ => throw new InvalidOperationException("no disk")));

        Assert.Null(ui.Spawn("Bad"));
        Assert.DoesNotContain(ui.Host.Apps, hosted => !hosted.IsClosed);
    }

    private static ProgramDefinition Thrower(string name) => Simple(name, build: context =>
    {
        var button = new Button(context.App, "Go");
        button.Activated += () => throw new InvalidOperationException("kaboom");
    });

    /// <summary>A running program's handler throws: the instance
    /// closes, the user lands on Home, and the error is in a message
    /// box there to read. Nothing unwinds through the host.</summary>
    [Fact]
    public void AHandlerThatThrowsClosesTheInstanceAndShowsTheError()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Home"), Thrower("Boom"));
        ui.Shell.HomeProgram = "Home";
        ui.Spawn("Home");
        var boom = ui.Spawn("Boom")!;

        Assert.True(ui.Press("enter"));
        ui.Expect("Home", "Boom closed: InvalidOperationException: kaboom OK button alt o");
        Assert.True(boom.IsClosed);
        Assert.Empty(ui.Shell.InstancesOf("Boom"));
        Assert.True(ui.Shell.InstancesOf("Home").Single().IsActive);
    }

    [Fact]
    public void AHandlerThatThrowsInHomeKeepsHomeAndShowsTheError()
    {
        using var ui = new ShellTestUi(Thrower("Home"));
        ui.Shell.HomeProgram = "Home";
        var home = ui.Spawn("Home")!;

        Assert.True(ui.Press("enter"));
        ui.Expect("Home failed: InvalidOperationException: kaboom OK button alt o");
        Assert.False(home.IsClosed);
        Assert.True(home.IsActive);
    }

    [Fact]
    public void WarningsRaisedBeforeAnyAppExistsAreHeldUntilOneDoes()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Home"));
        // No app yet, so this has nowhere to land.
        ui.Shell.Announce("The audio settings file was corrupt.");
        ui.ExpectNoSpeech();

        ui.Spawn("Home");

        // SPEECH: the held warning lands between the program's name and its focus, splitting the switch announcement.
        ui.Expect("Home", "The audio settings file was corrupt.", "Home list list empty");
    }

    [Fact]
    public void SaveStatePersistsRecencyAndOverridesAcrossShells()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lightspeed-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var host = MultiAppHost.Headless())
            {
                var shell = new Shell(host, new[] { TestPrograms.Program("Editor") },
                    new SettingsService(new SettingsStore(dir)), new FakeOpener());
                shell.Recency.Touch(TestPaths.Native(@"C:\a.txt"), false);
                shell.Router.SetOverride("txt",
                    new SavedOpener { Kind = OpenerKind.Executable });
                shell.SaveState();
            }

            using var freshHost = MultiAppHost.Headless();
            var fresh = new Shell(freshHost, new[] { TestPrograms.Program("Editor") },
                new SettingsService(new SettingsStore(dir)), new FakeOpener());
            Assert.Equal(TestPaths.Native(@"C:\a.txt"), fresh.Recency.RecentPaths[0].Path);
            Assert.Equal(OpenerKind.Executable, fresh.Router.OverrideFor("txt")!.Kind);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    // -- Open claims --

    /// <summary>A program whose instances take every argument (or
    /// none), recording what they took.</summary>
    private static ProgramDefinition Claimer(string name, bool takes, List<string> taken) =>
        Simple(name, build: context =>
        {
            _ = new ListBox(context.App, name + " list", Array.Empty<string>());
            context.OpenClaim = argument =>
            {
                if (takes)
                    taken.Add(argument);
                return takes;
            };
        });

    [Fact]
    public void AClaimingInstanceTakesTheArgumentAndStaysInTheBackground()
    {
        var taken = new List<string>();
        using var ui = new ShellTestUi(
            Claimer("Player", takes: true, taken), TestPrograms.Program("Editor"));
        var first = ui.Spawn("Player")!;
        ui.Spawn("Editor");

        var again = ui.Spawn("Player", argument: "song.mp3");
        ui.Expect("Sent to Player");

        Assert.Same(first, again);
        Assert.Single(ui.Shell.InstancesOf("Player"));
        Assert.False(first.IsActive);
        Assert.Equal(new[] { "song.mp3" }, taken);
    }

    [Fact]
    public void ADecliningClaimSpawnsAsUsual()
    {
        var taken = new List<string>();
        using var ui = new ShellTestUi(Claimer("Player", takes: false, taken));
        ui.Spawn("Player");

        var second = ui.Spawn("Player", argument: "song.mp3")!;

        Assert.True(second.IsActive);
        Assert.Equal(2, ui.Shell.InstancesOf("Player").Count());
        Assert.Empty(taken);
    }

    [Fact]
    public void ASpawnWithoutAnArgumentNeverAsksTheClaims()
    {
        var taken = new List<string>();
        using var ui = new ShellTestUi(Claimer("Player", takes: true, taken));
        ui.Spawn("Player");

        ui.Spawn("Player");

        Assert.Equal(2, ui.Shell.InstancesOf("Player").Count());
        Assert.Empty(taken);
    }

    [Fact]
    public void TheMostRecentlyActiveClaimerWins()
    {
        var taken = new List<string>();
        using var ui = new ShellTestUi(
            Claimer("Player", takes: true, taken), TestPrograms.Program("Editor"));
        var first = ui.Spawn("Player")!;
        var second = ui.Spawn("Player")!;
        ui.Shell.Activate(first);
        ui.Spawn("Editor");

        var taker = ui.Spawn("Player", argument: "song.mp3");

        Assert.Same(first, taker);
        Assert.NotSame(second, taker);
        Assert.Equal(2, ui.Shell.InstancesOf("Player").Count());
    }

    [Fact]
    public void TheSentToAnnouncementCanBeSwitchedOff()
    {
        var taken = new List<string>();
        using var ui = new ShellTestUi(
            Claimer("Player", takes: true, taken), TestPrograms.Program("Editor"));
        ui.Shell.Speech.AnnounceSentTo = false;
        ui.Spawn("Player");
        ui.Spawn("Editor");

        ui.Spawn("Player", argument: "song.mp3");

        ui.ExpectNoSpeech();
        Assert.Equal(new[] { "song.mp3" }, taken);
    }
}
