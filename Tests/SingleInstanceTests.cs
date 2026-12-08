using Lightspeed.Core;
using Srui;
using Xunit;

namespace Lightspeed.Tests;

/// <summary>One Lightspeed per session: a second launch hands its
/// command line to the first and leaves, and the first opens what it
/// was given.</summary>
public sealed class SingleInstanceTests
{
    private static string Name() => "lightspeed-tests-" + Guid.NewGuid().ToString("N");

    /// <summary>A claim as another launch would make it: on a thread
    /// of its own, since a mutex is re-entrant on the thread that
    /// holds it.</summary>
    private static (bool Became, string? Problem) ClaimElsewhere(
        string name, params string[] arguments)
    {
        (bool, string?) result = default;
        var thread = new Thread(() =>
        {
            var instance = SingleInstance.Claim(name, arguments, out var problem, answerMs: 2000, exitMs: 200);
            result = (instance is not null, problem);
            instance?.Dispose();
        });
        thread.Start();
        thread.Join();
        return result;
    }

    [Fact]
    public void ASecondLaunchHandsItsArgumentsToTheFirstAndLeaves()
    {
        var name = Name();
        using var first = SingleInstance.Claim(name, Array.Empty<string>(), out var problem);
        Assert.NotNull(first);
        Assert.Null(problem);
        Assert.Null(first.Take());

        var (became, why) = ClaimElsewhere(name, "--with", "Editor", @"C:\notes\a.txt");
        Assert.False(became);
        Assert.Null(why);

        IReadOnlyList<string>? taken = null;
        Poll.Until(() => (taken = first.Take()) is not null, "the hand-over to arrive");
        Assert.Equal(new[] { "--with", "Editor", @"C:\notes\a.txt" }, taken);
    }

    [Fact]
    public void ALaunchWithNoArgumentsStillArrives()
    {
        var name = Name();
        using var first = SingleInstance.Claim(name, Array.Empty<string>(), out _);
        Assert.NotNull(first);

        Assert.False(ClaimElsewhere(name).Became);
        IReadOnlyList<string>? taken = null;
        Poll.Until(() => (taken = first.Take()) is not null, "the hand-over to arrive");
        Assert.Empty(taken!);
    }

    [Fact]
    public void TheNameIsFreeOnceTheFirstHasGone()
    {
        var name = Name();
        SingleInstance.Claim(name, Array.Empty<string>(), out _)!.Dispose();

        var (became, problem) = ClaimElsewhere(name);
        Assert.True(became);
        Assert.Null(problem);
    }

    [Fact]
    public void AHolderThatDoesNotAnswerIsAProblemToSay()
    {
        var name = Name();
        // The name held with nobody listening: a shell that hung.
        using var held = new Mutex(true, @"Local\" + name);

        (bool Became, string? Problem) result = default;
        var thread = new Thread(() =>
        {
            var instance = SingleInstance.Claim(
                name, Array.Empty<string>(), out var problem, answerMs: 100, exitMs: 100);
            result = (instance is not null, problem);
        });
        thread.Start();
        thread.Join();

        Assert.False(result.Became);
        Assert.Equal("Lightspeed is already running, but it did not answer.", result.Problem);
        held.ReleaseMutex();
    }

    [Fact]
    public void ArgumentsAreAProgramAndPaths()
    {
        var launch = LaunchArguments.Parse(new[] { "--with", "Media Player", @"C:\a.mp3", @"C:\b.mp3" });
        Assert.Equal("Media Player", launch.Program);
        Assert.Equal(new[] { @"C:\a.mp3", @"C:\b.mp3" }, launch.Paths);

        var plain = LaunchArguments.Parse(new[] { @"C:\a.txt" });
        Assert.Null(plain.Program);
        Assert.Equal(new[] { @"C:\a.txt" }, plain.Paths);
    }

    [Fact]
    public void LocalPathsAreMadeAbsoluteAndRemoteOnesLeftAlone()
    {
        var made = LaunchArguments.Absolute(new[] { "--with", "Editor", "a.txt", "nas:/music/a.mp3" });
        Assert.Equal("--with", made[0]);
        Assert.Equal("Editor", made[1]);
        Assert.Equal(Path.GetFullPath("a.txt"), made[2]);
        Assert.Equal("nas:/music/a.mp3", made[3]);
    }

    [Fact]
    public void ADriveRootSurvivesItsOwnQuoting()
    {
        // Windows' command-line quoting of its drive roots.
        if (!OperatingSystem.IsWindows())
            return;
        // What "C:\" and "D:\music\" become on a command line: the
        // backslash escapes the closing quote.
        var made = LaunchArguments.Absolute(new[] { "C:\"", "D:\\music\"" });
        Assert.Equal(new[] { @"C:\", @"D:\music\" }, made);
    }

    /// <summary>A program that records what it was opened with.</summary>
    private static ProgramDefinition Taker(string name, List<string?> opened) => new()
    {
        Name = name,
        Build = context =>
        {
            opened.Add(context.Argument);
            _ = new ListBox(context.App, name + " list", Array.Empty<string>());
        },
    };

    [Fact]
    public void AHandOverComesForwardAndOpensInTheProgramItNames()
    {
        var opened = new List<string?>();
        using var ui = new ShellTestUi(TestPrograms.Program("Home"), Taker("Editor", opened));
        ui.Spawn("Home");
        var waiting = new Queue<IReadOnlyList<string>>();
        ui.Shell.Launches = () => waiting.Count > 0 ? waiting.Dequeue() : null;
        ui.Shell.Window.CloseHides = true;
        ui.Tick();
        ui.Host.RequestQuit();
        Assert.True(ui.Tray.IsWindowHidden);

        var path = Path.Combine(Path.GetTempPath(), "notes.txt");
        waiting.Enqueue(new[] { "--with", "Editor", path });
        ui.Tick();
        Assert.False(ui.Tray.IsWindowHidden);
        Assert.Equal(new[] { path }, opened);

        // Nothing to open: the window alone.
        ui.Host.RequestQuit();
        waiting.Enqueue(Array.Empty<string>());
        ui.Tick();
        Assert.False(ui.Tray.IsWindowHidden);
        Assert.Single(opened);
    }

    [Fact]
    public void AProgramThatIsNotInstalledIsSaid()
    {
        using var ui = new ShellTestUi(TestPrograms.Program("Home"));
        ui.Spawn("Home");
        ui.Drain();
        ui.Shell.OpenFromOutside(new[] { "--with", "Editor", @"C:\a.txt" });
        ui.Expect("Editor is not installed");
    }
}
