using Lightspeed.Testing;
using Lightspeed.Core;
using Lightspeed.Home;
using Srui;
using Xunit;

namespace Lightspeed.Tests;

public sealed class HomeProgramTests
{
    private static ShellTestUi HomeWith(params ProgramDefinition[] others) =>
        HomeWithRoot(HomeProgram.Create(), others);

    private static ShellTestUi HomeWithRoot(
        ProgramDefinition home, params ProgramDefinition[] others)
    {
        var definitions = new List<ProgramDefinition> { home };
        definitions.AddRange(others);
        return new ShellTestUi(definitions.ToArray());
    }

    /// <summary>An update reloads a program while the user is in the
    /// Programs list: the line under the cursor stays, says nothing,
    /// and starts the new definition; a program arriving above it
    /// moves the line down without a sound either.</summary>
    [Fact]
    public void AReloadLeavesTheProgramsListWhereItWas()
    {
        var player = TestPrograms.Program("Player");
        using var ui = HomeWith(TestPrograms.Program("Editor"), player);
        ui.Spawn("Home");
        ui.Press("alt+p");
        ui.Press("down");
        ui.Expect("Player");

        var updated = TestPrograms.Program("Player");
        var at = ui.Shell.Definitions.ToList().IndexOf(player);
        ui.Shell.Unregister(player);
        ui.Shell.Register(updated, at);
        ui.Wait(200);
        ui.ExpectNoSpeech();

        ui.Shell.Register(TestPrograms.Program("Atlas"), 1);
        ui.Wait(200);
        ui.ExpectNoSpeech();
        ui.Press("up");
        ui.Expect("Editor");
        ui.Press("down");
        ui.Press("enter");
        Assert.Same(updated, ui.Shell.DefinitionOf(Assert.Single(ui.Shell.InstancesOf("Player"))));
    }

    [Fact]
    public void HomeFocusLandsOnTheBlankSearchHub()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        ui.Spawn("Home");

        // Blank: nothing listed until something is typed, and "blank"
        // is the whole of it - no "empty" after it.
        ui.Expect("Home", "Search list blank alt s");
    }

    [Fact]
    public void ABlankHubHasNothingToArrowThrough()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        ui.Shell.Recency.Touch(TestPaths.Native(@"C:\notes.txt"), false);
        ui.Spawn("Home");

        Assert.True(ui.Press("down"));
        ui.Expect("blank");
    }

    [Fact]
    public void ClearingTheQuerySaysBlankNotNoResults()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        ui.Spawn("Home");
        ui.Type("e");

        Assert.True(ui.Press("backspace"));
        ui.Expect("blank");
    }

    [Fact]
    public void TypingReQueriesAndSpeaksTheFreshResults()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"), TestPrograms.Program("Player"));
        ui.Spawn("Home");

        Assert.True(ui.Type('p'));
        ui.Expect("Player, program 1 of 1");
    }

    [Fact]
    public void EnterOnAResultSpawnsTeachesAndResets()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        var home = ui.Spawn("Home")!;

        ui.Type("e");
        Assert.True(ui.Press("enter"));
        ui.Expect("Editor list list empty");

        Assert.True(ui.Shell.InstancesOf("Editor").Single().IsActive);
        Assert.Equal("Editor", Assert.Single(ui.Shell.Learned.For("e")).Title);
        // Started by name: a launch, which is what lifts it next time.
        Assert.Equal(1, ui.Shell.Recency.LaunchScore(SearchKeys.ForProgram("Editor")), 9);

        // Back home, the hub is blank again.
        ui.Host.Activate(home);
        ui.Input(InputKind.SpeakFocus);
        ui.Expect("Search list blank alt s");
    }

    [Fact]
    public void EnterOnAStartMenuProgramLaunchesTeachesAndResets()
    {
        var opener = new FakeOpener();
        opener.StartMenu.Add(new StartMenuEntry("PuTTY", "SimonTatham.PuTTY"));
        using var ui = new ShellTestUi(opener, HomeProgram.Create());
        ui.Shell.StartMenu.Refresh();
        ui.Spawn("Home");

        ui.Type("putty");
        ui.Expect("PuTTY, external program 1 of 1");
        Assert.True(ui.Press("enter"));

        Assert.Equal(new[] { "app:SimonTatham.PuTTY" }, opener.Calls);
        Assert.Equal("PuTTY", Assert.Single(ui.Shell.Learned.For("putty")).Title);
        Assert.Equal(1, ui.Shell.Recency.LaunchScore("app:SimonTatham.PuTTY"), 9);
        ui.Input(InputKind.SpeakFocus);
        ui.Expect("Search list blank alt s");
    }

    [Fact]
    public void AStartMenuProgramThatWillNotStartSaysSoAndKeepsTheQuery()
    {
        var opener = new FakeOpener { Succeeds = false };
        opener.StartMenu.Add(new StartMenuEntry("PuTTY", "SimonTatham.PuTTY"));
        using var ui = new ShellTestUi(opener, HomeProgram.Create());
        ui.Shell.StartMenu.Refresh();
        ui.Spawn("Home");

        ui.Type("putty");
        ui.Press("enter");

        ui.Expect("Could not start PuTTY");
        Assert.Equal(0, ui.Shell.Recency.LaunchScore("app:SimonTatham.PuTTY"));
    }

    [Fact]
    public void TaughtPicksSurfaceFirstForTheirQuery()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"), TestPrograms.Program("Ed2"));
        var home = ui.Spawn("Home")!;

        // Untaught, "Ed2" sorts first (equal scores, ordinal title
        // tie-break). Teach "e" → Editor by arrowing past it.
        ui.Type("e");
        ui.Expect("Ed2, program 1 of 2");
        ui.Press("down");
        ui.Expect("Editor, program 2 of 2");
        ui.Press("enter");
        Assert.Single(ui.Shell.InstancesOf("Editor"));

        ui.Host.Activate(home);
        ui.Type("e");
        ui.Expect("Editor, program 1 of 2");
    }

    [Fact]
    public void UnavailableLearnedPicksAnnounceInsteadOfActivating()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        ui.Shell.Learned.Learn("gone", new SearchResult(
            SearchKeys.ForPath(TestPaths.Native(@"C:\definitely\not\here-") + Guid.NewGuid() + ".txt"),
            "here.txt", "recent file", 1, new SearchAction.OpenPath(TestPaths.Native(@"C:\x"))));
        ui.Spawn("Home");

        ui.Type("gone");
        ui.Press("enter");

        ui.Expect("here.txt is unavailable");
        Assert.Single(ui.Host.Apps); // nothing spawned
    }

    [Fact]
    public void ShiftEnterOnAFileResultRaisesTheOpenWithChooser()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        string? chosen = null;
        ui.Shell.OpenWithChooser = (path, _) => chosen = path;
        ui.Shell.Recency.Touch(TestPaths.Native(@"C:\notes.txt"), false);
        ui.Spawn("Home");

        // "notes" puts the recent file under the cursor.
        ui.Type("notes");
        ui.Expect("notes.txt, recent file 1 of 1");

        Assert.True(ui.Press("shift+enter"));
        Assert.Equal(TestPaths.Native(@"C:\notes.txt"), chosen);
    }

    [Fact]
    public void ShiftEnterOnAFolderResultReportsItAsAFolder()
    {
        using var sandbox = new IndexSandbox();
        var folder = sandbox.Folder("lightspeed-home");
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        string? chosen = null;
        var wasDirectory = false;
        ui.Shell.OpenWithChooser = (path, isDirectory) =>
            (chosen, wasDirectory) = (path, isDirectory);
        ui.Shell.Recency.Touch(folder, true);
        ui.Spawn("Home");

        // "lightspeed" puts the recent folder under the cursor.
        ui.Type("lightspeed");
        Assert.True(ui.Press("shift+enter"));
        Assert.Equal(folder, chosen);
        Assert.True(wasDirectory);
    }

    [Fact]
    public void AnOpenWithPickClearsTheHubOnceTheChosenAppTakesFocus()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        // The chooser resolved to an in-shell program, as if the user
        // picked it from the dialog.
        ui.Shell.OpenWithChooser = (_, _) => ui.Shell.Spawn("Editor");
        ui.Shell.Recency.Touch(TestPaths.Native(@"C:\notes.txt"), false);
        var home = ui.Spawn("Home")!;

        ui.Type("notes");
        Assert.True(ui.Press("shift+enter"));
        Assert.Single(ui.Shell.InstancesOf("Editor"));

        ui.Host.Activate(home);
        ui.Input(InputKind.SpeakFocus);
        ui.Expect("Search list blank alt s");
    }

    [Fact]
    public void ACanceledOpenWithKeepsTheQuery()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        // The chooser opened and was dismissed: nothing takes focus.
        ui.Shell.OpenWithChooser = (_, _) => { };
        ui.Shell.Recency.Touch(TestPaths.Native(@"C:\notes.txt"), false);
        ui.Spawn("Home");

        ui.Type("notes");
        Assert.True(ui.Press("shift+enter"));

        ui.Input(InputKind.SpeakFocus);
        ui.Expect("Search list notes.txt, recent file 1 of 1 filter notes alt s");
    }

    [Fact]
    public void WindowFocusLossClearsTheHubSilently()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        ui.Shell.Recency.Touch(TestPaths.Native(@"C:\notes.txt"), false);
        var home = ui.Spawn("Home")!;
        ui.Type("notes");
        // FocusLost is raised directly, so the batch is opened by hand.
        ui.Drain();

        // An external launch takes the OS window's focus; the pump
        // surfaces that as the active app's FocusLost.
        home.App.FocusLost?.Invoke();
        // Home is still the active app, so a spoken reset would land
        // over the program that just opened - it must say nothing.
        ui.ExpectNoSpeech();

        ui.Input(InputKind.SpeakFocus);
        ui.Expect("Search list blank alt s");
    }

    [Fact]
    public void ShiftEnterOnAProgramResultDoesNotChooseAndSaysSo()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        var chooserCalls = 0;
        ui.Shell.OpenWithChooser = (_, _) => chooserCalls++;
        ui.Spawn("Home");

        // "e" puts the Editor program under the cursor.
        ui.Type("e");
        Assert.True(ui.Press("shift+enter"));
        ui.Expect("Programs do not have an Open With menu");
        Assert.Equal(0, chooserCalls);
    }

    /// <summary>An external launch may never take the window's focus -
    /// the program opened behind, or is slow to start - so Enter
    /// itself blanks the box rather than waiting for FocusLost.</summary>
    [Fact]
    public void EnterOnAnExternalFileBlanksTheHubWithoutFocusLoss()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        ui.Shell.Recency.Touch(TestPaths.Native(@"C:\tool.exe"), false);
        ui.Spawn("Home");

        ui.Type("tool");
        Assert.True(ui.Press("enter"));
        Assert.Contains(TestPaths.Native(@"default:C:\tool.exe"), ui.Opener.Calls);

        ui.Input(InputKind.SpeakFocus);
        ui.Expect("Search list blank alt s");
    }

    [Fact]
    public void AnActivationTheSystemRefusedKeepsTheQuery()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        ui.Opener.Succeeds = false;
        ui.Shell.Recency.Touch(TestPaths.Native(@"C:\tool.exe"), false);
        ui.Spawn("Home");

        ui.Type("tool");
        Assert.True(ui.Press("enter"));
        ui.Expect("Could not run tool.exe");

        ui.Input(InputKind.SpeakFocus);
        ui.Expect("Search list tool.exe, recent file 1 of 1 filter tool alt s");
    }

    /// <summary>A provider returning one fixed result for any query.</summary>
    private sealed class FixedProvider : ISearchProvider
    {
        private readonly SearchResult _result;

        public FixedProvider(SearchResult result) => _result = result;

        public IEnumerable<SearchResult> Search(string query)
        {
            yield return _result;
        }
    }

    private static ProgramDefinition Contributor(int precedence) => new()
    {
        Name = "Contributor",
        UserVisible = false,
        Capabilities = new Capability[]
        {
            new Capability.ContributesSearch(
                _ => new FixedProvider(new SearchResult(
                    SearchKeys.ForProgram("Editor"), "Hijacked", "program", 100_000,
                    new SearchAction.Spawn("Editor"))),
                precedence),
        },
        Build = context => _ = new ListBox(context.App, "x", Array.Empty<string>()),
    };

    [Fact]
    public void ContributedPrecedenceDecidesDedupOwnership()
    {
        // Above Programs, the contributed provider claims the key
        // first: its result stands in for the program's.
        using var ui = HomeWith(TestPrograms.Program("Editor"), Contributor(SearchPrecedence.Programs + 10));
        ui.Spawn("Home");
        ui.Type("e");
        ui.Expect("Hijacked, program 1 of 1");
    }

    [Fact]
    public void ContributedProvidersDefaultBelowPrograms()
    {
        // At the default rung the program claims the key first; the
        // duplicate is dropped, so the top-scored "Hijacked" cannot
        // appear.
        using var ui = HomeWith(TestPrograms.Program("Editor"), Contributor(SearchPrecedence.Contributed));
        ui.Spawn("Home");
        ui.Type("e");
        ui.Expect("Editor, program 1 of 1");
    }

    [Fact]
    public void ProgramsAndTasksListsSitBehindTheHub()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        var home = ui.Spawn("Home")!;
        var editor = ui.Spawn("Editor")!;
        ui.Host.Activate(home);

        Assert.True(ui.Press("tab"));
        ui.Expect("Programs list Editor alt p");

        Assert.True(ui.Press("tab"));
        ui.Expect("Tasks list Editor alt t");

        Assert.True(ui.Press("enter"));
        Assert.True(editor.IsActive);
    }

    [Fact]
    public void AltMnemonicsJumpBetweenTheHomeLists()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        ui.Spawn("Home");

        Assert.True(ui.Press("alt+p"));
        ui.Expect("Programs list Editor alt p");

        Assert.True(ui.Press("alt+t"));
        ui.Expect("Tasks list empty alt t");

        Assert.True(ui.Press("alt+s"));
        ui.Expect("Search list blank alt s");
    }

    /// <summary>Gated fake filesystem: like the real provider it
    /// ignores short queries, so exactly one worker ever reaches the
    /// gate. Each batch waits for its own <see cref="Release"/>.</summary>
    private sealed class GatedStreamer : IStreamingSearchProvider
    {
        private readonly SemaphoreSlim _gate = new(0);
        public required Func<string, IReadOnlyList<SearchResult>>[] Batches { get; init; }

        public void Release() => _gate.Release();

        public IEnumerable<IReadOnlyList<SearchResult>> Search(
            string query, CancellationToken cancellation)
        {
            if (query.Length < 2)
                yield break;
            foreach (var batch in Batches)
            {
                _gate.Wait(TimeSpan.FromSeconds(10));
                yield return batch(query);
            }
        }
    }

    [Fact]
    public void FirstStreamedResultsReadInFullWithCompletion()
    {
        var streamer = new GatedStreamer
        {
            Batches = new Func<string, IReadOnlyList<SearchResult>>[]
            {
                query => new[]
                {
                    new SearchResult("path:c:\\zz-streamed.txt", "zz-streamed.txt", "file", 5,
                        new SearchAction.OpenPath(TestPaths.Native(@"C:\zz-streamed.txt"))),
                },
            },
        };
        using var ui = HomeWithRoot(HomeProgram.CreateWithStreaming(new[] { streamer }));
        ui.Spawn("Home");
        ui.Type("zz");

        // The first results landing in an empty pool read in full -
        // not held back until completion. The stream's one batch and
        // its completion land on the same poll, so completion arrives
        // as a suffix.
        streamer.Release();
        ui.UntilHeard(u => u.Contains("complete"), "the streamed result and completion");
        ui.Expect("zz-streamed.txt, file 1 of 1 complete");

        // The streamed result is live under the cursor.
        ui.Input(InputKind.SpeakFocus);
        ui.Expect("Search list zz-streamed.txt, file 1 of 1 filter zz alt s");
    }

    [Fact]
    public void LaterBatchesSpeakOnlyTheGrownTotal()
    {
        var streamer = new GatedStreamer
        {
            Batches = new Func<string, IReadOnlyList<SearchResult>>[]
            {
                _ => new[]
                {
                    new SearchResult("path:c:\\zz-first.txt", "zz-first.txt", "file", 9,
                        new SearchAction.OpenPath(TestPaths.Native(@"C:\zz-first.txt"))),
                },
                _ => new[]
                {
                    new SearchResult("path:c:\\zz-second.txt", "zz-second.txt", "file", 5,
                        new SearchAction.OpenPath(TestPaths.Native(@"C:\zz-second.txt"))),
                },
            },
        };
        using var ui = HomeWithRoot(HomeProgram.CreateWithStreaming(new[] { streamer }));
        ui.Spawn("Home");
        ui.Type("zz");

        streamer.Release();
        ui.UntilHeard(u => u.Contains("1 of 1"), "the first batch");
        ui.Expect("zz-first.txt, file 1 of 1");

        // The second batch sorts below the cursor's item: the total
        // grew but nothing under the cursor changed, so the position
        // is spoken with the completion - no re-read of the item.
        streamer.Release();
        ui.UntilHeard(u => u.Contains("complete"), "the second batch and completion");
        ui.Expect("1 of 2 complete");
    }

    [Fact]
    public void AnEmptyPoolStaysSilentWhileStreamsStillRun()
    {
        var streamer = new GatedStreamer
        {
            Batches = new Func<string, IReadOnlyList<SearchResult>>[]
            {
                _ => Array.Empty<SearchResult>(),
            },
        };
        using var ui = HomeWithRoot(HomeProgram.CreateWithStreaming(new[] { streamer }));
        ui.Spawn("Home");

        // Nothing matches "zz" synchronously, but the stream is still
        // out - no verdict may be spoken yet.
        ui.Type("zz");
        ui.ExpectNoSpeech();
        ui.Wait(300);
        ui.ExpectNoSpeech();

        // Completion delivers the verdict.
        streamer.Release();
        ui.UntilHeard(u => u.Contains("no results"), "the verdict");
        ui.Expect("no results");
    }

    [Fact]
    public void ClosedTasksLeaveTheList()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        var home = ui.Spawn("Home")!;
        var editor = ui.Spawn("Editor")!;
        editor.Close();
        ui.Host.Activate(home);

        ui.Press("tab");
        Assert.True(ui.Press("tab"));
        ui.Expect("Tasks list empty alt t");
    }

    /// <summary>A background app closing while Home is in front gives
    /// Home no activation to refresh on; the task list follows from
    /// Home's own pulse, polling the host's version.</summary>
    [Fact]
    public void TasksListFollowsACloseWhileHomeIsInFront()
    {
        using var ui = HomeWith(TestPrograms.Program("Editor"));
        var home = ui.Spawn("Home")!;
        var editor = ui.Spawn("Editor")!;
        ui.Host.Activate(home);

        editor.Close();
        ui.Wait(200);

        ui.Press("tab");
        Assert.True(ui.Press("tab"));
        ui.Expect("Tasks list empty alt t");
    }

    /// <summary>The task list's order is the "Task list order"
    /// setting: as opened by default, the last used first, or by name.
    /// A change is picked up on Home's pulse, and the cursor stays on
    /// its task through a reorder.</summary>
    [Fact]
    public void TasksListOrderFollowsTheSetting()
    {
        using var ui = HomeWith(
            TestPrograms.Program("Mango"), TestPrograms.Program("Apple"), TestPrograms.Program("Zebra"));
        var home = ui.Spawn("Home")!;
        ui.Spawn("Mango");
        ui.Spawn("Apple");
        ui.Spawn("Zebra");
        ui.Host.Activate(home);

        Assert.True(ui.Press("alt+t"));
        ui.Expect("Tasks list Mango alt t");
        Assert.True(ui.Press("down"));
        ui.Expect("Apple");

        HomeSettings.From(ui.Shell.Settings).TaskOrder = TaskOrder.Recent;
        ui.Wait(200);
        Assert.True(ui.Press("home"));
        ui.Expect("Zebra");
        Assert.True(ui.Press("down"));
        ui.Expect("Apple");
        Assert.True(ui.Press("down"));
        ui.Expect("Mango");

        // The cursor is on Mango; by name it is second.
        HomeSettings.From(ui.Shell.Settings).TaskOrder = TaskOrder.Alphabetical;
        ui.Wait(200);
        Assert.True(ui.Press("up"));
        ui.Expect("Apple");
    }
}
