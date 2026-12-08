using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using Lightspeed.Core;
using Srui;
using XtermTerminal = XTerm.Terminal;
using XTerm.Options;
using XKey = XTerm.Input.Key;
using XMods = XTerm.Input.KeyModifiers;

[assembly: ProgramAssembly(typeof(Lightspeed.Terminal.TerminalEntry))]

namespace Lightspeed.Terminal;

public sealed class TerminalEntry : IProgramEntry
{
    public IEnumerable<ProgramDefinition> Programs(ProgramServices services) =>
        new[] { TerminalProgram.Create() };
}

/// <summary>A terminal: a shell in a Windows pseudo-console, its screen
/// kept by an XTerm.NET buffer and read out as lines. The buffer does
/// what a pipe could not - Python and git and ssh see a real console, a
/// progress bar that rewrites its line is heard once at its final value,
/// and Ctrl+C interrupts the running command. A keyboard lock
/// (Ctrl+Shift+Space) sends every key to the console - Tab, Ctrl+W,
/// all of it - until the same combo releases. Full-screen programs
/// (vim, nano) take the alternate screen, which locks by itself and is
/// read by comparing settled frames: navigation speaks where the
/// cursor lands, typing echoes what appeared, redraws speak their new
/// lines, and released, the output box holds the screen for review.</summary>
public static class TerminalProgram
{
    public const string ProgramName = "Terminal";

    /// <summary>The pseudo-console size, which the screen buffer matches.
    /// Wide so ordinary output does not wrap into extra lines; tall
    /// enough that a screenful is rare. The window has no geometry of
    /// its own - this is a virtual console feeding a line reader.</summary>
    public const int Cols = 220;
    public const int Rows = 50;

    /// <summary>The quiet, on the app clock, after which the screen is
    /// read: the rows the cursor has left behind, then the row it rests
    /// on - a prompt, waiting for its command. Nothing is read while
    /// output is arriving, because the console draws a row in pieces -
    /// an absolute cursor move, part of the line, another move - and a
    /// row committed mid-draw is heard as a fragment of the command.</summary>
    public const int IdleFlushMs = 30;

    public static ProgramDefinition Create(IProcessLauncher? launcher = null)
    {
        var processes = launcher ?? new PtyLauncher();
        return new ProgramDefinition
        {
            Name = ProgramName,
            Tagline = "console emulator for arbitrary TUI programs",
            SettingsKey = "terminal",
            Capabilities = new Capability[]
            {
                // Below Explorer, so a folder opens there by default and
                // here through Open With. An executable or a script runs
                // on activation as Windows would; here through Open With
                // it runs in a shell, its output read. A remote folder
                // cannot be a working directory, so none is taken.
                new Capability.OpensFolders(Priority: -1),
                OperatingSystem.IsMacOS()
                    ? new Capability.OpensFiles("command", "sh", "zsh")
                    : new Capability.OpensFiles("exe", "com", "bat", "cmd"),
                new Capability.DeclaresSettings(shell =>
                {
                    var s = shell.Settings.Get("terminal", TerminalJsonContext.Default.TerminalSettings);
                    return new SettingDescriptor[]
                    {
                        new SettingDescriptor.Text("Shell",
                            "The program each terminal runs: an executable on the path, or a full path.",
                            Get: () => s.Shell,
                            Set: v =>
                            {
                                s.Shell = v.Trim().Length == 0 ? TerminalSettings.DefaultShell : v.Trim();
                                return null;
                            })
                        {
                            Keywords = new[] { "powershell", "cmd", "pwsh", "console", "zsh", "bash" },
                        },
                    };
                }),
            },
            Build = context => _ = new Instance(context, processes),
        };
    }

    private sealed class Instance
    {
        private readonly ProgramContext _context;
        private readonly IProcessLauncher _launcher;
        private readonly TerminalSettings _settings;
        private readonly ConsolePane _pane;
        private readonly XtermTerminal _screen;
        private IProcessSession? _session;
        private Command _lockCommand = null!;
        private bool _locked;
        private string _program = "";   // the command line the console runs: the shell, or an executable argument
        private int _emitted;          // lines already emitted, in current buffer coordinates
        private ulong _lastOutputAt;
        private string? _tailSpoken;    // the cursor row's text last spoken as a tail
        private string? _pendingEcho;   // a submitted command, silenced when the shell echoes it
        private bool _harvested;        // the quiet screen has been read; nothing new since

        // ── Alternate-screen state ──
        private string[]? _mirror;      // the alt screen as last settled, one right-trimmed string per row; null in line mode
        private int _mirrorX, _mirrorY; // the console cursor at the last settle
        private bool _mirrorFresh;      // no settle yet since the alt screen opened
        private string _transcript = ""; // the line transcript set aside while the output box mirrors the screen
        private int _transcriptCursor;
        private bool _autoLocked;       // the alt screen took the lock, so leaving it releases
        private readonly List<(SentKey Kind, ulong At)> _sent = new(); // keys forwarded since the last settle
        private string _title = "";     // the console title as last pushed into the task name

        private SruiApp App => _context.App;

        public Instance(ProgramContext context, IProcessLauncher launcher)
        {
            _context = context;
            _launcher = launcher;
            _settings = context.Settings(TerminalJsonContext.Default.TerminalSettings);
            _pane = new ConsolePane(App)
            {
                HostClaims = context.Shell.HostClaims,
                // The screen buffer consumes the escapes; the pane has
                // none to strip. Blank rows it does strip: a transcript
                // is read line by line, and an empty one is a wasted
                // arrow.
                StripAnsi = false,
                // Control letters are the console's: Ctrl+C interrupts.
                ControlMode = true,
            };
            _pane.Submitted += OnSubmitted;
            _pane.RawInput += OnRawInput;

            _lockCommand = context.AppCommands.Add(new Command
            {
                Name = "Lock Keys",
                Category = "Terminal",
                Description = "Every key goes to the console, Tab and shortcuts included, until the combo releases it",
                Binding = KeyCombo.CtrlShift(Key.Space),
                Execute = ToggleLock,
                Enabled = () => _locked || _session is not null,
            });

            _screen = new XtermTerminal(new TerminalOptions
            {
                Cols = Cols,
                Rows = Rows,
                Scrollback = 5000,
            });
            _screen.Buffer.Trimmed += n => _emitted = Math.Max(0, _emitted - n);

            App.StartTicker(1).Tick += OnTick;
            context.Hosted.Closed += () => _session?.Dispose();

            var argument = context.Argument is { Length: > 0 } a ? a : null;
            var file = argument is not null && File.Exists(argument) ? argument : null;
            var folder = argument is not null && Directory.Exists(argument) ? argument
                : file is not null ? Path.GetDirectoryName(file) ?? file
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            // Opened on an executable: it is the console's own program,
            // with no shell started underneath it - the session is that
            // program's, and ends when it does.
            _program = file ?? _settings.Shell;
            UpdateTaskName();
            Start(folder);
        }

        /// <summary>The task name is what the console says it is: the
        /// title (OSC 0/2) every shell and full-screen program sets,
        /// which is how Windows Terminal names its tabs too. Never
        /// spoken on change; the task switcher reads it. cmd's idle
        /// title is its own full path, so a title that is a path is
        /// shown as its file name.</summary>
        private void UpdateTaskName()
        {
            var title = Regex.Replace(_title.Trim(), @"\s+", " ");
            if (title.Length > 0 && (title.Contains('\\') || title.Contains('/'))
                && !title.Contains(' ') && Path.GetFileName(title) is { Length: > 0 } name)
                title = name;
            if (title.Length > MaxTitle)
                title = title[..MaxTitle];
            _context.Hosted.Name = $"{(title.Length > 0 ? title : ProgramLabel)}, {ProgramName}";
        }

        private const int MaxTitle = 60;

        private void Start(string folder)
        {
            try
            {
                _session = _launcher.Start(_program, folder, Cols, Rows);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _session = null;
                _pane.Append($"{ProgramLabel} did not start: {e.Message}");
            }
        }

        /// <summary>What the transcript calls the running program: the
        /// shell as configured, or an executable's file name; a shell
        /// given as a path (macOS's /bin/zsh) is called by its name.</summary>
        private string ProgramLabel =>
            _program == _settings.Shell && !_program.Contains('/') ? _program : Path.GetFileName(_program);

        private void OnSubmitted(string line)
        {
            if (_session is null || _session.HasExited)
            {
                _pane.Append($"{ProgramLabel} is not running");
                return;
            }
            // The console echoes typed input; that echo is the
            // transcript's copy of the command, silenced when it lands.
            _pendingEcho = line;
            _session.Write(line + "\r");
        }

        /// <summary>A key the pane hands over - every key while locked,
        /// the control letters otherwise - encoded by the emulator's own
        /// keyboard layer, which owns the terminal's input modes
        /// (application cursor keys and their kin), and written to the
        /// console. Ctrl+C is a real interrupt this way: the 0x03 byte
        /// raises it in the running command, and at an idle prompt the
        /// shell just takes a new line.</summary>
        private void OnRawInput(InputEvent input)
        {
            if (_session is null)
                return;
            if (input.Kind == InputKind.TypeChar)
            {
                RecordSent(SentKey.Typed);
                _session.Write(input.Ch > 0xFFFF
                    ? char.ConvertFromUtf32((int)input.Ch)
                    : _screen.GenerateCharInput((char)input.Ch, XMods.None));
                return;
            }
            if (KeyCombo.FromInput(input) is not { } combo)
                return;
            // A terminal's Control key: Ctrl on Windows; on a Mac the
            // Control key itself (a combo's Win there), Command being
            // the editor's and the system's, never the program's.
            var mac = _context.Hosted.App.KeyboardConvention == KeyboardConvention.Mac;
            if (mac ? combo.Ctrl : combo.Win)
                return;
            var controlHeld = mac ? combo.Win : combo.Ctrl;
            RecordSent(Classify(combo, controlHeld));
            var mods = (controlHeld ? XMods.Control : XMods.None)
                | (combo.Alt ? XMods.Alt : XMods.None)
                | (combo.Shift ? XMods.Shift : XMods.None);
            string encoded;
            if (SpecialKey(combo.Key) is { } special)
                encoded = _screen.GenerateKeyInput(special, mods);
            else if (combo.Key == Key.Space)
                encoded = _screen.GenerateCharInput(' ', mods);
            else if (combo.Key.IsChar(out var ch))
            {
                if (combo.Shift)
                {
                    ch = char.ToUpperInvariant(ch);
                    mods &= ~XMods.Shift;
                }
                encoded = _screen.GenerateCharInput(ch, mods);
            }
            else
            {
                return; // media keys and bare modifiers have no console form
            }
            if (encoded.Length != 0)
                _session.Write(encoded);
        }

        /// <summary>What a forwarded key was, as far as the speech
        /// policy cares: the arrow cluster's unit of speech is known
        /// from the key itself; everything else defers to what the
        /// cursor actually did.</summary>
        private enum SentKey
        {
            Vertical,       // up, down, page up, page down
            Horizontal,     // left, right, home, end
            WordHorizontal, // ctrl+left, ctrl+right
            Typed,          // a character, backspace, delete
            Other,
        }

        private void RecordSent(SentKey kind)
        {
            if (_mirror is null)
                return;
            if (_sent.Count >= 128)
                _sent.RemoveAt(0);
            _sent.Add((kind, App.Now));
        }

        private static SentKey Classify(KeyCombo combo, bool control)
        {
            var key = combo.Key;
            if (key == Key.Up || key == Key.Down || key == Key.PageUp || key == Key.PageDown)
                return control || combo.Alt ? SentKey.Other : SentKey.Vertical;
            if (key == Key.Left || key == Key.Right)
                return combo.Alt ? SentKey.Other
                    : control ? SentKey.WordHorizontal : SentKey.Horizontal;
            if (key == Key.Home || key == Key.End)
                return control || combo.Alt ? SentKey.Other : SentKey.Horizontal;
            if (key == Key.Backspace || key == Key.Delete || key == Key.Space)
                return control || combo.Alt ? SentKey.Other : SentKey.Typed;
            if (key.IsChar(out _))
                return control || combo.Alt ? SentKey.Other : SentKey.Typed;
            return SentKey.Other;
        }

        private static XKey? SpecialKey(Key key)
        {
            if (key.IsF(out var n) && n is >= 1 and <= 12)
                return (XKey)((int)XKey.F1 + n - 1);
            if (key == Key.Enter) return XKey.Enter;
            if (key == Key.Tab) return XKey.Tab;
            if (key == Key.Escape) return XKey.Escape;
            if (key == Key.Backspace) return XKey.Backspace;
            if (key == Key.Delete) return XKey.Delete;
            if (key == Key.Up) return XKey.UpArrow;
            if (key == Key.Down) return XKey.DownArrow;
            if (key == Key.Left) return XKey.LeftArrow;
            if (key == Key.Right) return XKey.RightArrow;
            if (key == Key.Home) return XKey.Home;
            if (key == Key.End) return XKey.End;
            if (key == Key.PageUp) return XKey.PageUp;
            if (key == Key.PageDown) return XKey.PageDown;
            return null;
        }

        // ── The lock ──
        // Locked, the console gets the real program whole: every key the
        // input receives - Tab, Ctrl+W, the palette combo - is forwarded,
        // and only the lock command's own combo is left for the shell,
        // so pressing it again is the release. The focus keys are
        // captured too, so the user cannot wander off the input while
        // locked; review lives in released mode.

        private void ToggleLock()
        {
            if (_locked)
                Release();
            else
                Lock();
        }

        private void Lock(bool announce = true)
        {
            if (_locked || _session is null)
                return;
            _locked = true;
            _autoLocked = false;
            _pane.Input.Focus();
            _pane.RawMode = true;
            _pane.HostClaims = combo => _lockCommand.Bindings.Contains(combo);
            if (announce)
                App.Announce("Lock");
        }

        private void Release()
        {
            if (!_locked)
                return;
            _locked = false;
            _pane.RawMode = false;
            _pane.HostClaims = _context.Shell.HostClaims;
            App.Announce("Release");
        }

        private void OnTick()
        {
            if (_session is null)
                return;
            var arrived = false;
            while (_session.TryRead(out var chunk))
            {
                _screen.Write(chunk);
                arrived = true;
            }
            if (arrived)
            {
                _lastOutputAt = App.Now;
                _harvested = false;
                SyncTitle();
            }

            if (_screen.IsAlternateBufferActive)
            {
                if (_mirror is null)
                    EnterAltScreen();
                if (!_harvested && App.Now - _lastOutputAt >= IdleFlushMs)
                {
                    _harvested = true;
                    SettleAlt();
                }
                CheckExit();
                return;
            }
            if (_mirror is not null)
                LeaveAltScreen(releaseAuto: true);

            if (!_harvested && App.Now - _lastOutputAt >= IdleFlushMs)
            {
                _harvested = true;
                Harvest();
            }

            CheckExit();
        }

        /// <summary>Once the output is quiet: emit the lines the cursor
        /// has left behind since last time, then the row it now rests on
        /// - the prompt. A committed line reads its final cell content,
        /// so a carriage-return rewrite (a progress bar) is heard once,
        /// when it is done, not once per update.</summary>
        private void Harvest()
        {
            var buffer = _screen.Buffer;
            var cursor = buffer.BaseY + buffer.Y;
            for (var i = _emitted; i < cursor; i++)
                Emit(LineAt(i), committed: true);
            _emitted = cursor;

            if (_tailSpoken is null)
            {
                var tail = LineAt(cursor);
                if (tail.Length != 0)
                {
                    Emit(tail, committed: false);
                    _tailSpoken = tail;
                }
            }
        }

        private string LineAt(int index) =>
            _screen.Buffer.GetLine(index)?.TranslateToString(true, 0, -1) ?? "";

        // ── The alternate screen ──
        // A full-screen program draws on a grid rather than appending
        // lines, so the transcript model stops here: the output box
        // becomes a mirror of the screen, maintained by in-place row
        // edits so a reviewing cursor keeps its row, and speech comes
        // from comparing each settled frame with the last. The console's
        // cursor is the program's own - every frame parks it with CUP -
        // so Buffer.X/Y is exact, never inferred.

        private void EnterAltScreen()
        {
            _transcript = _pane.Output.Text;
            _transcriptCursor = _pane.Output.CursorPosition;
            _pane.Output.ReplaceRange(0, _pane.Output.Length, new string('\n', Rows - 1));
            _pane.Output.CursorPosition = 0;
            _pane.Output.Suppress(Fields.Value, Fields.SelectedText);
            _mirror = new string[Rows];
            Array.Fill(_mirror, "");
            _mirrorX = 0;
            _mirrorY = 0;
            _mirrorFresh = true;
            _sent.Clear();
            if (_locked)
            {
                App.Announce("Full-screen");
            }
            else if (_session is not null)
            {
                Lock();
                _autoLocked = true;
            }
        }

        /// <summary>Back to the line world: the transcript returns to
        /// the box, and a lock the alt screen took goes with it - a lock
        /// the user chose stays theirs.</summary>
        private void LeaveAltScreen(bool releaseAuto)
        {
            _mirror = null;
            _pane.Output.ReplaceRange(0, _pane.Output.Length, _transcript);
            _pane.Output.CursorPosition = _transcriptCursor;
            _pane.Output.Suppress(Fields.Value, Fields.SelectedText);
            _transcript = "";
            var wasAuto = _autoLocked;
            _autoLocked = false;
            if (releaseAuto && wasAuto)
                Release();
        }

        /// <summary>One settled frame of the alternate screen: read the
        /// grid and cursor, speak what the change means (locked, with a
        /// visible cursor - a hidden cursor is a program painting a
        /// dashboard, spoken never and reviewed instead), and fold the
        /// changed rows into the mirror bottom-up so earlier offsets
        /// hold. Row edits are in place and the grid never gains or
        /// loses a line, so a reviewing cursor's row index is stable.</summary>
        private void SettleAlt()
        {
            var buffer = _screen.Buffer;
            var prev = _mirror!;
            var rows = new string[Rows];
            for (var i = 0; i < Rows; i++)
                rows[i] = LineAt(buffer.BaseY + i);
            var x = buffer.X;
            var y = Math.Clamp(buffer.Y, 0, Rows - 1); // the alt buffer has no scrollback: BaseY is 0

            if (_locked && _screen.CursorVisible)
                SpeakAltDelta(prev, rows, y, x);
            _sent.Clear();
            _mirrorFresh = false;

            var offset = new int[Rows];
            var at = 0;
            for (var i = 0; i < Rows; i++)
            {
                offset[i] = at;
                at += prev[i].Length + 1;
            }
            for (var i = Rows - 1; i >= 0; i--)
                if (rows[i] != prev[i])
                    _pane.Output.ReplaceRange(offset[i], offset[i] + prev[i].Length, rows[i]);
            _mirror = rows;
            _mirrorX = x;
            _mirrorY = y;
        }

        /// <summary>Keys this old are not what the current output is
        /// answering; a frame arriving later is the program's own.</summary>
        private const int NavAttributionMs = 2000;

        /// <summary>The full-screen speech policy, one frame at a
        /// time. The caret suppresses the diff, as NVDA's does: a
        /// frame that answers navigation reads from where the cursor
        /// landed, and the rows that changed alongside it - vim's ruler
        /// on every motion - stay quiet. Keys we forwarded ourselves
        /// decide granularity outright; motions a program defines (vim's
        /// w is a plain letter) fall back to what the cursor actually
        /// did.</summary>
        private void SpeakAltDelta(string[] prev, string[] now, int y, int x)
        {
            var changed = new List<int>();
            for (var i = 0; i < Rows; i++)
                if (now[i] != prev[i])
                    changed.Add(i);

            // The first frame is read whole, as NVDA reads a console's
            // new text: blank rows skipped, and a row repeating the one
            // just spoken skipped too, so vim's column of tildes is one
            // "~", not forty. This is what carries nano's title bar and
            // welcome line, which the cursor's row alone would miss.
            if (_mirrorFresh)
            {
                string? spoken = null;
                foreach (var row in now)
                {
                    if (row.Length == 0 || row == spoken)
                        continue;
                    App.Announce(row);
                    spoken = row;
                }
                return;
            }

            var cutoff = App.Now >= (ulong)NavAttributionMs ? App.Now - (ulong)NavAttributionMs : 0;
            bool any = false, vertical = false, word = false, typedOrOther = false;
            foreach (var (kind, sentAt) in _sent)
            {
                if (sentAt < cutoff)
                    continue;
                any = true;
                switch (kind)
                {
                    case SentKey.Vertical: vertical = true; break;
                    case SentKey.WordHorizontal: word = true; break;
                    case SentKey.Horizontal: break;
                    default: typedOrOther = true; break;
                }
            }

            // The arrow cluster is deterministic: we sent it, so the
            // unit of speech is known, and the frame is its answer.
            if (any && !typedOrOther)
            {
                if (vertical)
                    App.Announce(RowText(now, y));
                else if (word)
                    App.Announce(WordAt(now, y, x));
                else
                    App.Announce(CharAt(now, y, x));
                return;
            }

            if (changed.Count == 0)
            {
                if (y != _mirrorY)
                    App.Announce(RowText(now, y));
                else if (x != _mirrorX)
                    App.Announce(CharAt(now, y, x));
                return;
            }

            // The cursor changed rows: it landed somewhere, and that row
            // is the answer whatever else repainted.
            if (y != _mirrorY)
            {
                App.Announce(RowText(now, y));
                return;
            }

            // An in-place edit of the cursor row: a clean insertion is
            // the echo of what was typed, a clean removal is what a
            // delete took. A wholesale rewrite falls through.
            if (changed.Contains(y))
            {
                var (inserted, removed) = RowDelta(prev[y], now[y]);
                if (inserted.Length != 0 && removed.Length == 0)
                {
                    App.Announce(inserted);
                    return;
                }
                if (removed.Length != 0 && inserted.Length == 0)
                {
                    App.Announce(removed);
                    return;
                }
            }
            else if (x != _mirrorX)
            {
                App.Announce(CharAt(now, y, x));
                return;
            }

            // A redraw: the genuinely new lines - an LCS against the
            // previous frame, so a scroll's surviving lines stay quiet -
            // then the cursor's row when it changed and was not just
            // spoken (a deleted line speaks its successor).
            var last = -1;
            foreach (var i in InsertedRows(prev, now))
            {
                if (now[i].Length == 0)
                    continue;
                App.Announce(now[i]);
                last = i;
            }
            if (changed.Contains(y) && last != y)
                App.Announce(RowText(now, y));
        }

        private static string RowText(string[] rows, int y) =>
            rows[y].Length == 0 ? "blank" : rows[y];

        private static string CharAt(string[] rows, int y, int x)
        {
            var row = rows[y];
            if (x >= row.Length)
                return "blank";
            return row[x] == ' ' ? "space" : row[x].ToString();
        }

        private static string WordAt(string[] rows, int y, int x)
        {
            var row = rows[y];
            if (x >= row.Length)
                return "blank";
            var end = row.IndexOf(' ', x);
            var wordText = end < 0 ? row[x..] : row[x..end];
            return wordText.Length == 0 ? "space" : wordText;
        }

        /// <summary>Common-prefix, common-suffix split of one row's
        /// change: what the new text gained and what the old lost.</summary>
        private static (string Inserted, string Removed) RowDelta(string prev, string now)
        {
            var limit = Math.Min(prev.Length, now.Length);
            var p = 0;
            while (p < limit && prev[p] == now[p])
                p++;
            var s = 0;
            while (s < limit - p && prev[prev.Length - 1 - s] == now[now.Length - 1 - s])
                s++;
            return (now[p..(now.Length - s)], prev[p..(prev.Length - s)]);
        }

        /// <summary>The rows of the new frame with no match in the old,
        /// by longest common subsequence - so a one-line scroll inserts
        /// one line, not fifty shifted ones.</summary>
        private static IEnumerable<int> InsertedRows(string[] prev, string[] now)
        {
            var m = prev.Length;
            var n = now.Length;
            var dp = new int[m + 1, n + 1];
            for (var i = m - 1; i >= 0; i--)
                for (var j = n - 1; j >= 0; j--)
                    dp[i, j] = prev[i] == now[j]
                        ? dp[i + 1, j + 1] + 1
                        : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            var inserted = new List<int>();
            int a = 0, b = 0;
            while (a < m && b < n)
            {
                if (prev[a] == now[b])
                {
                    a++;
                    b++;
                }
                else if (dp[a + 1, b] >= dp[a, b + 1])
                {
                    a++;
                }
                else
                {
                    inserted.Add(b++);
                }
            }
            while (b < n)
                inserted.Add(b++);
            return inserted;
        }

        private void Emit(string line, bool committed)
        {
            // A committed line the idle pass already spoke as a tail is
            // not spoken twice; the shell's echo of a command is not
            // spoken at all.
            if (committed && _tailSpoken is { } spoken && line == spoken)
            {
                _tailSpoken = null;
                _pane.Append(line, speak: false);
                return;
            }
            _tailSpoken = null;
            if (committed && _pendingEcho is { } echo && line.EndsWith(echo, StringComparison.Ordinal))
            {
                _pendingEcho = null;
                _pane.Append(line, speak: false);
                return;
            }
            _pane.Append(line);
        }

        private void SyncTitle()
        {
            var title = _screen.Title ?? "";
            if (title == _title)
                return;
            _title = title;
            UpdateTaskName();
        }

        private void CheckExit()
        {
            if (_session is null || !_session.HasExited)
                return;
            while (_session.TryRead(out var chunk))
                _screen.Write(chunk);
            // A program that died on the alternate screen never sent the
            // switch back; the transcript returns before the exit lands
            // in it. The trailing Release below covers the lock.
            if (_mirror is not null)
                LeaveAltScreen(releaseAuto: false);
            if (!_screen.IsAlternateBufferActive)
                Harvest();
            var code = _session.ExitCode;
            _session.Dispose();
            _session = null;
            _title = "";
            UpdateTaskName();
            _pane.Append(code == 0 ? $"{ProgramLabel} exited" : $"{ProgramLabel} exited with code {code}");
            // A dead console must not keep eating the keyboard.
            Release();
        }
    }
}

public sealed class TerminalSettings
{
    /// <summary>cmd: over a console it starts in tens of milliseconds
    /// where PowerShell takes a second, and prints no banner. PowerShell
    /// is a field away; its interactive niceties (PSReadLine) are off
    /// under a screen reader anyway. On macOS, the user's own login
    /// shell, as Terminal.app runs - zsh unless they chose another.</summary>
    public static readonly string DefaultShell = OperatingSystem.IsWindows()
        ? "cmd.exe"
        : Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } own ? own : "/bin/zsh";

    public string Shell { get; set; } = DefaultShell;
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(TerminalSettings))]
public sealed partial class TerminalJsonContext : JsonSerializerContext
{
}
