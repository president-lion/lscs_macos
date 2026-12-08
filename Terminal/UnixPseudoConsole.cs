using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Lightspeed.Terminal;

/// <summary>A process behind a macOS pseudo-terminal, the counterpart of
/// <see cref="PseudoConsole"/>: <see cref="Output"/> is the VT stream it
/// draws, <see cref="Input"/> its keyboard. The terminal is opened with
/// posix_openpt, and the shell started behind it with posix_spawn,
/// through script(1), which gives the shell a session whose controlling
/// terminal relays ours: Ctrl+C interrupts the command it runs, job
/// control works, and a program asking for a password finds a TTY. Signals the
/// runtime ignores or blocks (SIGPIPE above all) are put back to their
/// defaults in the child. Closing the terminal hangs the session up, and
/// what is left of it is killed, so nothing outlives the shell.</summary>
internal sealed class UnixPseudoConsole : IPseudoTerminal
{
    private readonly int _master;
    private readonly int _pid;
    private int? _exitCode;
    private bool _disposed;

    public Stream Output { get; }
    public Stream Input { get; }
    public int ProcessId => _pid;

    /// <param name="program">The program's path, or a name found on the
    /// PATH, started with <paramref name="arguments"/>.</param>
    public UnixPseudoConsole(string program, IReadOnlyList<string> arguments,
        string workingDirectory, int cols, int rows)
    {
        _master = posix_openpt(O_RDWR | O_NOCTTY);
        if (_master < 0 || grantpt(_master) != 0 || unlockpt(_master) != 0)
            throw new InvalidOperationException("Could not open a pseudo-terminal", new Win32Exception());
        var slave = Marshal.PtrToStringUTF8(ptsname(_master))
            ?? throw new InvalidOperationException("The pseudo-terminal has no name");
        // Ours alone: the child must not inherit the master.
        fcntl(_master, F_SETFD, FD_CLOEXEC);
        Resize(cols, rows);

        // posix_spawn opens the terminal before it makes the session, so
        // the terminal never becomes the session's controlling one, and
        // making it so needs the child itself to ask (TIOCSCTTY) between
        // fork and exec - which managed code cannot safely be. script(1),
        // on every Mac, does exactly that around the shell on a terminal
        // of its own, and relays it byte for byte with ours in raw mode;
        // -q leaves its banner out, and /dev/null takes its typescript.
        var path = Resolve(program);
        var argv = new List<string> { Script, "-q", "/dev/null", path };
        argv.AddRange(arguments);
        var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            // Another terminal's identity is not this one's: Apple's
            // Terminal.app variables would make zsh restore that
            // terminal's saved session here.
            .Where(e => (string)e.Key is not ("TERM" or "COLUMNS" or "LINES" or "TERM_PROGRAM"
                or "TERM_PROGRAM_VERSION" or "TERM_SESSION_ID" or "SHELL_SESSION_ID"))
            .Select(e => $"{e.Key}={e.Value}")
            .Append("TERM=xterm-256color")
            .ToList();
        _pid = Spawn(Script, argv, env, slave, workingDirectory);

        Output = new FileStream(new SafeFileHandle(dup(_master), ownsHandle: true), FileAccess.Read, 1);
        Input = new FileStream(new SafeFileHandle(dup(_master), ownsHandle: true), FileAccess.Write, 1);
    }

    /// <summary>Wait, for up to two seconds, until script(1) has put our
    /// terminal into raw mode. It switches with TCSAFLUSH, which throws
    /// away whatever was typed before, so nothing is written until it
    /// has: the first write waits, and later ones find it done.</summary>
    public void WaitUntilRelaying()
    {
        if (_relaying)
            return;
        var deadline = Environment.TickCount64 + 2000;
        var termios = new byte[TermiosSize];
        while (Environment.TickCount64 < deadline && !HasExited)
        {
            if (tcgetattr(_master, termios) == 0
                && (BitConverter.ToUInt64(termios, LflagOffset) & ICANON) == 0)
                break;
            Thread.Sleep(10);
        }
        _relaying = true;
    }

    private bool _relaying;

    /// <summary>A bare name, as the shell would find it on the PATH.</summary>
    private static string Resolve(string program)
    {
        if (program.Contains('/'))
            return program;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin")
                     .Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, program);
            if (File.Exists(candidate))
                return candidate;
        }
        throw new InvalidOperationException($"Could not start {program}: not found");
    }

    private static unsafe int Spawn(string path, List<string> argv, List<string> env, string slave, string cwd)
    {
        nint actions = 0, attributes = 0;
        var strings = new List<nint>();
        nint Utf8(string s)
        {
            var p = Marshal.StringToCoTaskMemUTF8(s);
            strings.Add(p);
            return p;
        }
        var args = stackalloc nint[argv.Count + 1];
        var envp = new nint[env.Count + 1];
        try
        {
            for (var i = 0; i < argv.Count; i++)
                args[i] = Utf8(argv[i]);
            args[argv.Count] = 0;
            for (var i = 0; i < env.Count; i++)
                envp[i] = Utf8(env[i]);
            envp[env.Count] = 0;

            Check(posix_spawn_file_actions_init(&actions));
            // Opened after the session is made (POSIX_SPAWN_SETSID), so
            // the terminal becomes the session's controlling one.
            Check(posix_spawn_file_actions_addopen(&actions, 0, Utf8(slave), O_RDWR, 0));
            Check(posix_spawn_file_actions_adddup2(&actions, 0, 1));
            Check(posix_spawn_file_actions_adddup2(&actions, 0, 2));
            if (Directory.Exists(cwd))
                Check(posix_spawn_file_actions_addchdir_np(&actions, Utf8(cwd)));

            Check(posix_spawnattr_init(&attributes));
            uint all = 0xFFFFFFFF, none = 0;
            Check(posix_spawnattr_setsigdefault(&attributes, &all));
            Check(posix_spawnattr_setsigmask(&attributes, &none));
            Check(posix_spawnattr_setflags(&attributes,
                (short)(POSIX_SPAWN_SETSID | POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK)));

            int pid;
            fixed (nint* e = envp)
            {
                var error = posix_spawn(&pid, Utf8(path), &actions, &attributes, args, e);
                if (error != 0)
                    throw new InvalidOperationException(
                        $"Could not start {path}: {new Win32Exception(error).Message}");
            }
            return pid;
        }
        finally
        {
            if (actions != 0)
                posix_spawn_file_actions_destroy(&actions);
            if (attributes != 0)
                posix_spawnattr_destroy(&attributes);
            foreach (var p in strings)
                Marshal.FreeCoTaskMem(p);
        }
    }

    private static void Check(int error)
    {
        if (error != 0)
            throw new InvalidOperationException("Could not prepare the shell", new Win32Exception(error));
    }

    public bool HasExited
    {
        get
        {
            if (_disposed || _exitCode is not null)
                return true;
            int status;
            var reaped = waitpid(_pid, out status, WNOHANG);
            if (reaped == _pid)
            {
                _exitCode = (status & 0x7F) == 0 ? (status >> 8) & 0xFF : 128 + (status & 0x7F);
                return true;
            }
            // Reaped by someone else, or never ours: gone either way.
            if (reaped < 0)
            {
                _exitCode = -1;
                return true;
            }
            return false;
        }
    }

    public int ExitCode => HasExited ? _exitCode ?? -1 : -1;

    public void Resize(int cols, int rows)
    {
        var size = new WinSize { Rows = (ushort)rows, Cols = (ushort)cols };
        ioctl(_master, TIOCSWINSZ, ref size);
    }

    /// <summary>The shell and everything in its session.</summary>
    public void Kill()
    {
        if (_pid > 0 && !HasExited)
        {
            kill(-_pid, SIGKILL);
            kill(_pid, SIGKILL);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        // Hang up first, as closing a terminal window does, then make
        // sure; and reap, so no zombie is left.
        if (!HasExited)
        {
            kill(-_pid, SIGHUP);
            Kill();
            waitpid(_pid, out _, 0);
        }
        _disposed = true;
        Output.Dispose();
        Input.Dispose();
        close(_master);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize
    {
        public ushort Rows, Cols, XPixel, YPixel;
    }

    // From <fcntl.h>, <sys/ttycom.h>, <spawn.h>, <signal.h> on macOS.
    private const int O_RDWR = 0x2;
    private const int O_NOCTTY = 0x20000;
    private const int F_SETFD = 2;
    private const int FD_CLOEXEC = 1;
    private const ulong TIOCSWINSZ = 0x80087467;
    private const int POSIX_SPAWN_SETSIGDEF = 0x04;
    private const int POSIX_SPAWN_SETSIGMASK = 0x08;
    private const int POSIX_SPAWN_SETSID = 0x400;
    private const int WNOHANG = 1;
    private const int SIGHUP = 1;
    private const int SIGKILL = 9;

    private const string Script = "/usr/bin/script";

    // struct termios on macOS: four tcflag_t (unsigned long) flags, the
    // control characters, the two speeds; c_lflag is the fourth flag.
    private const int TermiosSize = 72;
    private const int LflagOffset = 24;
    private const ulong ICANON = 0x100;

    private const string Libc = "libc";

    [DllImport(Libc, SetLastError = true)] private static extern int posix_openpt(int flags);
    [DllImport(Libc, SetLastError = true)] private static extern int grantpt(int fd);
    [DllImport(Libc, SetLastError = true)] private static extern int unlockpt(int fd);
    [DllImport(Libc)] private static extern nint ptsname(int fd);
    [DllImport(Libc)] private static extern int fcntl(int fd, int command, int value);
    [DllImport(Libc)] private static extern int ioctl(int fd, ulong request, ref WinSize size);
    [DllImport(Libc)] private static extern int dup(int fd);
    [DllImport(Libc)] private static extern int tcgetattr(int fd, byte[] termios);
    [DllImport(Libc)] private static extern int close(int fd);
    [DllImport(Libc)] private static extern int kill(int pid, int signal);
    [DllImport(Libc)] private static extern int waitpid(int pid, out int status, int options);

    [DllImport(Libc)] private static extern unsafe int posix_spawn(
        int* pid, nint path, nint* actions, nint* attributes, nint* argv, nint* envp);
    [DllImport(Libc)] private static extern unsafe int posix_spawn_file_actions_init(nint* actions);
    [DllImport(Libc)] private static extern unsafe int posix_spawn_file_actions_destroy(nint* actions);
    [DllImport(Libc)] private static extern unsafe int posix_spawn_file_actions_addopen(
        nint* actions, int fd, nint path, int flags, int mode);
    [DllImport(Libc)] private static extern unsafe int posix_spawn_file_actions_adddup2(nint* actions, int fd, int newFd);
    [DllImport(Libc)] private static extern unsafe int posix_spawn_file_actions_addchdir_np(nint* actions, nint path);
    [DllImport(Libc)] private static extern unsafe int posix_spawnattr_init(nint* attributes);
    [DllImport(Libc)] private static extern unsafe int posix_spawnattr_destroy(nint* attributes);
    [DllImport(Libc)] private static extern unsafe int posix_spawnattr_setflags(nint* attributes, short flags);
    [DllImport(Libc)] private static extern unsafe int posix_spawnattr_setsigdefault(nint* attributes, uint* signals);
    [DllImport(Libc)] private static extern unsafe int posix_spawnattr_setsigmask(nint* attributes, uint* signals);
}
