using System.Collections.Concurrent;
using Lightspeed.Terminal;
using Srui;
using Xunit;

namespace Lightspeed.Tests;

public sealed class TerminalTests
{
    /// <summary>What a test's shell is called: cmd.exe on Windows, the
    /// user's own on macOS (zsh).</summary>
    private static readonly string Shell = Path.GetFileName(TerminalSettings.DefaultShell);

    private sealed class FakeSession : IProcessSession
    {
        private readonly ConcurrentQueue<string> _chunks = new();

        public List<string> Writes { get; } = new();
        public bool HasExited { get; private set; }
        public int ExitCode { get; private set; }
        public bool Killed { get; private set; }
        public bool Disposed { get; private set; }

        /// <summary>Feed the terminal VT, exactly as a console would.</summary>
        public void Emit(string chunk) => _chunks.Enqueue(chunk);

        public void Exit(int code)
        {
            ExitCode = code;
            HasExited = true;
        }

        public void Write(string text) => Writes.Add(text);
        public bool TryRead(out string chunk) => _chunks.TryDequeue(out chunk!);

        public void Kill()
        {
            Killed = true;
            HasExited = true;
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeLauncher : IProcessLauncher
    {
        public List<(string Shell, string Folder, FakeSession Session)> Started { get; } = new();
        public FakeSession Last => Started[^1].Session;

        public IProcessSession Start(string shell, string workingDirectory, int cols, int rows)
        {
            var session = new FakeSession();
            Started.Add((shell, workingDirectory, session));
            return session;
        }
    }

    private static (ShellTestUi ui, FakeLauncher launcher) Start(string? argument = null)
    {
        var (ui, launcher, _) = StartHosted(argument);
        return (ui, launcher);
    }

    private static (ShellTestUi ui, FakeLauncher launcher, HostedApp hosted) StartHosted(
        string? argument = null, KeyboardConvention convention = KeyboardConvention.Windows)
    {
        var launcher = new FakeLauncher();
        var ui = new ShellTestUi(TerminalProgram.Create(launcher));
        ui.Host.KeyboardConvention = convention;
        var hosted = ui.Spawn(TerminalProgram.ProgramName, argument)!;
        return (ui, launcher, hosted);
    }

    /// <summary>A tick for the output to be read, then the quiet after
    /// which the screen is spoken; what the quiet speaks is the step.</summary>
    private static void Settle(ShellTestUi ui)
    {
        ui.Wait(1);
        ui.Wait(TerminalProgram.IdleFlushMs);
    }

    [Fact]
    public void SpawningStartsTheShellAndLandsOnTheInput()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        ui.Expect($"{Shell}, Terminal", "console input blank");
        var started = launcher.Started.Single();
        Assert.Equal(TerminalSettings.DefaultShell, started.Shell);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), started.Folder);
    }

    [Fact]
    public void AFolderArgumentIsTheWorkingDirectory()
    {
        var folder = Path.GetTempPath().TrimEnd('\\');
        var (ui, launcher) = Start(folder);
        using var _ = ui;
        Assert.Equal(folder, launcher.Started.Single().Folder);
    }

    [Fact]
    public void AnExecutableArgumentRunsInItsOwnFolder()
    {
        var file = Path.Combine(Path.GetTempPath(), "lightspeed-terminal-test.bat");
        File.WriteAllText(file, "@echo off\r\necho ran\r\n");
        try
        {
            var (ui, launcher) = Start(file);
            using var _ = ui;
            // The executable is the console's own program; no shell is
            // started first.
            var started = launcher.Started.Single();
            Assert.Equal(file, started.Shell);
            Assert.Equal(Path.GetDirectoryName(file), started.Folder);
            Assert.Empty(launcher.Last.Writes);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ACommandIsSentWithACarriageReturnAndItsEchoIsSilentButKept()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        ui.Type("dir");
        ui.Press("enter");
        ui.ExpectNoSpeech();
        Assert.Equal(new[] { "dir\r" }, launcher.Last.Writes);

        // The console echoes "C:\>dir" on the prompt row, then the output.
        launcher.Last.Emit("C:\\lscs>dir\r\nfoo.txt\r\nbar.txt\r\n");
        Settle(ui);
        ui.Expect("foo.txt", "bar.txt");
        // The echoed command is in the transcript, read back line by line.
        ui.Press("tab");
        ui.Expect("output bar.txt");
        ui.Press("up");
        ui.Expect("foo.txt");
        ui.Press("up");
        ui.Expect("C:\\lscs>dir");
    }

    [Fact]
    public void BlankLinesAreDroppedFromTheTranscript()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        // cmd pads its output: a blank row after the echo, one after
        // the listing, one before the next prompt.
        launcher.Last.Emit("C:\\lscs>dir\r\n\r\nfoo.txt\r\n\r\n\r\nC:\\lscs>");
        Settle(ui);
        ui.Expect("C:\\lscs>dir", "foo.txt", "C:\\lscs>");
        // Nothing but the three lines is in the transcript to arrow over.
        ui.Press("tab");
        ui.Expect("output C:\\lscs>");
        ui.Press("up");
        ui.Expect("foo.txt");
        ui.Press("up");
        ui.Expect("C:\\lscs>dir");
        ui.Press("up");
        ui.Expect("Top, C:\\lscs>dir");
    }

    [Fact]
    public void APromptWithNoNewlineIsSpokenOnceTheOutputGoesQuiet()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        launcher.Last.Emit("C:\\Users\\me>");
        ui.Wait(1);
        ui.ExpectNoSpeech();
        Settle(ui);
        ui.Expect("C:\\Users\\me>");
    }

    [Fact]
    public void ALineSplitAcrossChunksArrivesWhole()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        launcher.Last.Emit("hel");
        Settle(ui);
        launcher.Last.Emit("lo\r\n");
        Settle(ui);
        ui.Expect("hello");
    }

    [Fact]
    public void ARowDrawnInPiecesIsHeardOnceItIsWhole()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        ui.Type("print(1)");
        ui.Press("enter");
        // The console echoes the command with a cursor move in the
        // middle of it, and then the answer; the pieces arrive apart.
        launcher.Last.Emit("C:\\lscs>print(");
        ui.Wait(1);
        ui.ExpectNoSpeech();
        launcher.Last.Emit("\x1b[1;1HC:\\lscs>print(1)\r\n1\r\n");
        Settle(ui);
        ui.Expect("1");
    }

    [Fact]
    public void ACarriageReturnProgressBarIsHeardOnceAtItsFinalValue()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        launcher.Last.Emit("Working:   0%");
        launcher.Last.Emit("\rWorking:  50%");
        launcher.Last.Emit("\rWorking: 100%\r\n");
        Settle(ui);
        ui.Expect("Working: 100%");
    }

    [Fact]
    public void AnsiColourIsStrippedByTheScreen()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        launcher.Last.Emit("\x1b[32mgreen\x1b[0m\r\n");
        Settle(ui);
        ui.Expect("green");
    }

    [Fact]
    public void AFullScreenProgramLocksAndItsFirstFrameIsReadWhole()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        launcher.Last.Emit("\x1b[?1049h");
        ui.Wait(1);
        ui.Expect("Lock");
        // The first frame is read whole - this is what carries a title
        // bar and a welcome line, not just the cursor's row.
        launcher.Last.Emit("alpha line\r\nbeta line\x1b[1;1H");
        Settle(ui);
        ui.Expect("alpha line", "beta line");
        // Leaving restores the lock and the transcript, and the line
        // world resumes.
        launcher.Last.Emit("\x1b[?1049l");
        ui.Wait(1);
        ui.Expect("Release");
        launcher.Last.Emit("back at the prompt\r\n");
        Settle(ui);
        ui.Expect("back at the prompt");
    }

    [Fact]
    public void AFirstFrameCollapsesItsRepeatedRows()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        // vim's empty-buffer column of tildes reads once.
        launcher.Last.Emit("\x1b[?1049hone line\r\n~\r\n~\r\n~\x1b[1;1H");
        Settle(ui);
        ui.Expect("one line", "~");
    }

    [Fact]
    public void APagersFirstFrameReadsTheWholePage()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        // A pager parks its cursor on the bottom row's prompt.
        launcher.Last.Emit("\x1b[?1049h\x1b[1;1Hpage one line\x1b[50;1H:");
        Settle(ui);
        ui.Expect("page one line", ":");
    }

    [Fact]
    public void ArrowsOnTheAltScreenSpeakWhereTheCursorLandsAndSuppressTheRuler()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        var session = launcher.Last;
        session.Emit("\x1b[?1049halpha line\r\nbeta line\x1b[1;1H");
        Settle(ui);
        ui.Expect("alpha line", "beta line");
        // The program answers a Down with a cursor move plus a ruler
        // repaint on the bottom row; the landing row alone is spoken.
        ui.Press("down");
        Assert.Equal("\x1b[B", session.Writes[^1]);
        session.Emit("\x1b[50;1H2,1 All\x1b[2;1H");
        Settle(ui);
        ui.Expect("beta line");
    }

    [Fact]
    public void TypingOnTheAltScreenEchoesWhatActuallyAppeared()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        var session = launcher.Last;
        session.Emit("\x1b[?1049halpha line\x1b[1;1H");
        Settle(ui);
        ui.Expect("alpha line");
        ui.Type("x");
        Assert.Equal("x", session.Writes[^1]);
        // The program redraws the row with the insertion; the insertion
        // is the echo.
        session.Emit("\x1b[1;1Hxalpha line\x1b[1;2H");
        Settle(ui);
        ui.Expect("x");
    }

    [Fact]
    public void ReleasingOverTheAltScreenLeavesTheMirrorForReview()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        launcher.Last.Emit("\x1b[?1049halpha line\r\nbeta line\x1b[1;1H");
        Settle(ui);
        ui.Expect("alpha line", "beta line");
        ui.Press("ctrl+shift+space");
        ui.Expect("Release");
        // Released, Tab is SRUI's again and the output box holds the
        // screen, one row per line, readable in place.
        ui.Press("tab");
        ui.Expect("output alpha line");
        ui.Press("down");
        ui.Expect("beta line");
        // Locking again pins the input and interaction resumes; the
        // outcome first, the landing after.
        ui.Press("ctrl+shift+space");
        ui.Expect("Lock", "input blank");
    }

    [Fact]
    public void ASessionDyingOnTheAltScreenRestoresTheTranscript()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        launcher.Last.Emit("hello\r\n");
        Settle(ui);
        ui.Expect("hello");
        launcher.Last.Emit("\x1b[?1049hvim screen\x1b[1;1H");
        Settle(ui);
        ui.Expect("vim screen");
        launcher.Last.Exit(1);
        ui.Wait(1);
        ui.Expect($"{Shell} exited with code 1", "Release");
        // The transcript is back, with the exit appended to it.
        ui.Press("tab");
        ui.Expect($"output {Shell} exited with code 1");
    }

    /// <summary>On a Mac the terminal's Control key is Control (a
    /// combo's Win), and Command is the editor's: Command+C copies.</summary>
    [Fact]
    public void OnAMacControlCIsTheInterruptAndCommandCIsNot()
    {
        var (ui, launcher, _) = StartHosted(convention: KeyboardConvention.Mac);
        using var _ui = ui;
        var session = launcher.Last;
        ui.Press("win+c");
        Assert.Equal(new[] { "\x03" }, session.Writes);
        ui.Press("ctrl+c");
        Assert.Equal(new[] { "\x03" }, session.Writes);
    }

    [Fact]
    public void ControlCSendsAnInterruptWithoutKilling()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        var session = launcher.Last;
        ui.Press("ctrl+c");
        Assert.Equal(new[] { "\x03" }, session.Writes);
        Assert.False(session.Killed);
        Assert.Single(launcher.Started);
    }

    [Fact]
    public void ExitingIsReportedAndCommandsAfterItAreRefused()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        launcher.Last.Emit("bye\r\n");
        launcher.Last.Exit(3);
        ui.Wait(1);
        ui.Expect("bye", $"{Shell} exited with code 3");
        Assert.True(launcher.Last.Disposed);
        ui.Type("dir");
        ui.Press("enter");
        ui.Expect($"{Shell} is not running");
    }

    [Fact]
    public void TheShellsOwnKeysStillReachIt()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        var hosted = ui.Shell.Active!;
        Assert.True(ui.Press("ctrl+w"));
        ui.Tick();
        Assert.True(hosted.IsClosed);
        Assert.True(launcher.Last.Disposed);
    }

    [Fact]
    public void LockingForwardsEveryKeyAndReleasingRestoresTheLine()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        var session = launcher.Last;
        ui.Press("ctrl+shift+space");
        ui.Expect("Lock");

        ui.Type("a");
        ui.Press("tab");
        ui.Press("up");
        ui.Press("escape");
        ui.Press("ctrl+w");
        Assert.Equal(new[] { "a", "\t", "\x1b[A", "\x1b", "\x17" }, session.Writes);
        // Ctrl+W went to the console, not the shell: nothing closed.
        Assert.False(ui.Shell.Active!.IsClosed);

        ui.Press("ctrl+shift+space");
        ui.Expect("Release");
        ui.Type("d");
        ui.Press("enter");
        Assert.Equal("d\r", session.Writes[^1]);
    }

    [Fact]
    public void TheLockHonoursApplicationCursorKeys()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        var session = launcher.Last;
        session.Emit("\x1b[?1h");
        ui.Wait(1);
        ui.Press("ctrl+shift+space");
        ui.Expect("Lock");
        ui.Press("up");
        Assert.Equal("\x1bOA", session.Writes[^1]);
    }

    [Fact]
    public void TheLockReleasesWhenTheSessionExits()
    {
        var (ui, launcher) = Start();
        using var _ = ui;
        ui.Press("ctrl+shift+space");
        ui.Expect("Lock");
        launcher.Last.Exit(0);
        ui.Wait(1);
        ui.Expect($"{Shell} exited", "Release");
        // The line editor is back: a submitted line is refused in words,
        // not swallowed by a dead console's lock.
        ui.Type("x");
        ui.Press("enter");
        ui.Expect($"{Shell} is not running");
    }

    [Fact]
    public void ARealShellAnswers()
    {
        using var ui = new ShellTestUi(TerminalProgram.Create());
        ui.Spawn(TerminalProgram.ProgramName);
        ui.Type("echo hi");
        ui.Press("enter");
        ui.UntilHeard(u => u == "hi", "the shell's answer", timeoutMs: 20000);
    }

    /// <summary>The macOS pseudo-terminal: the shell is the leader of
    /// a session whose controlling terminal is ours - so /dev/tty opens,
    /// as it does for a program asking for a password - and the Control
    /// key, under the Mac convention, interrupts the running command
    /// rather than the shell.</summary>
    [Fact]
    public void OnAMacTheShellOwnsItsTerminalAndControlCInterrupts()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        using var ui = new ShellTestUi(TerminalProgram.Create());
        ui.Host.KeyboardConvention = KeyboardConvention.Mac;
        ui.Spawn(TerminalProgram.ProgramName);
        ui.Type(": </dev/tty && echo owned");
        ui.Press("enter");
        ui.UntilHeard(u => u == "owned", "the terminal's owner", timeoutMs: 20000);

        ui.Type("sleep 30");
        ui.Press("enter");
        // Interrupting before the command has started would interrupt
        // the shell's reading of it instead.
        ui.Until(() => System.Diagnostics.Process.GetProcessesByName("sleep").Length > 0,
            "the command to start", timeoutMs: 10000);
        ui.Press("win+c");
        ui.Type("echo back");
        ui.Press("enter");
        ui.UntilHeard(u => u == "back", "the shell after the interrupt", timeoutMs: 10000);
    }

    [Fact]
    public void TheConsoleTitleIsTheTaskName()
    {
        var (ui, launcher, hosted) = StartHosted();
        using var _ = ui;
        Assert.Equal($"{Shell}, Terminal", hosted.Name);

        // A full-screen program names itself; the task switcher says
        // which one, and nothing is spoken for the change itself.
        launcher.Last.Emit("\x1b]2;foo.txt - VIM\x07");
        ui.Wait(1);
        ui.ExpectNoSpeech();
        Assert.Equal("foo.txt - VIM, Terminal", hosted.Name);

        // cmd's idle title is its own path: the file name is enough.
        // cmd's idle title is its full path; zsh's is the folder, so a
        // path is what is sent either way.
        launcher.Last.Emit("\x1b]0;" + (OperatingSystem.IsWindows()
            ? "C:\\WINDOWS\\system32\\cmd.exe" : TerminalSettings.DefaultShell) + "\x07");
        ui.Wait(1);
        Assert.Equal($"{Shell}, Terminal", hosted.Name);

        launcher.Last.Emit("\x1b]2;" + new string('x', 100) + "\x07");
        ui.Wait(1);
        Assert.Equal(new string('x', 60) + ", Terminal", hosted.Name);
    }

    [Fact]
    public void ExitingDropsTheTitle()
    {
        var (ui, launcher, hosted) = StartHosted();
        using var _ = ui;
        launcher.Last.Emit("\x1b]2;rory@box: ~\x07");
        ui.Wait(1);
        Assert.Equal("rory@box: ~, Terminal", hosted.Name);
        launcher.Last.Exit(0);
        ui.Wait(1);
        Assert.Equal($"{Shell}, Terminal", hosted.Name);
    }
}
