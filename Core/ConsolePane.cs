using Srui;

namespace Lightspeed.Core;

/// <summary>An input line and a spoken, append-only transcript: the
/// shape of a command line, a REPL, a chat, a MUD client, a build log.
/// A group with role "console" holding an <see cref="Input"/> (role
/// "input") and a read-only <see cref="Output"/> (role "output"), so
/// entering it hears "console input blank" and the tab within hears
/// "output blank".
///
/// Lines appended (<see cref="Append"/>) are spoken unless the caller
/// says otherwise. While the user is reading the output, their place
/// is kept - except when the cursor is on the last line with nothing
/// selected, where it follows the new text; while they are anywhere
/// else, the output's cursor always seeks to the end, so tabbing in
/// lands on the newest line. Bare typing, Backspace, and Enter in
/// the output are forwarded to the input without moving focus, so a
/// simple command can be typed while reviewing the transcript. A
/// forwarded key runs the input's own editor - the input does not know
/// where it came from - so it echoes and answers exactly as it would
/// focused. Nothing with a modifier is: a key with Ctrl or Alt
/// on it works the widget the reader is in, and the program's control
/// keys are reached by tabbing to the input. Up and Down in the input cycle the lines entered
/// before - blank ones are not kept - and say when there is no further
/// to go: "Top, dir", "Bottom, blank". Enter raises <see cref="Submitted"/> with the line and
/// clears the input; echoing it into the transcript is the program's
/// call (<c>Append(line, speak: false)</c>).
///
/// Control letters are the editor's own by default: Ctrl+C copies in
/// either box, and a combo the box has no meaning for passes on to
/// whatever else claims it. In <see cref="ControlMode"/> the input's
/// belong to the program instead: Ctrl plus a letter there is raised
/// on <see cref="RawInput"/>, so the input's own clipboard is
/// Ctrl+Shift+X, C, and V, and its select-all Ctrl+Shift+A - except
/// the keys <see cref="HostClaims"/>
/// names, which pass to the host untouched. The output is a reader's
/// widget and keeps its own in every mode: Ctrl+C there copies. In
/// <see cref="RawMode"/> every key the input receives - typing, Enter,
/// arrows, Backspace, the clipboard, and the focus keys too (Tab, tree
/// navigation, Escape), since the focused widget has first claim in
/// dispatch - is raised on <see cref="RawInput"/> instead of acted on,
/// for a program driving something that reads keys rather than lines.
/// The output keeps its review keys and focus navigation in every mode
/// and hands over only what it forwards.
///
/// Under the Mac keyboard convention the program's control letters are
/// the Control key's, as in Terminal.app: Control plus a letter (Win in
/// a combo there) is raised in <see cref="ControlMode"/>, and Command
/// plus a letter stays the editor's - Command+C copies, Command+V
/// pastes - with no shifted letters needed.</summary>
public sealed class ConsolePane : Srui.Group
{
    /// <summary>The role of the group, spoken "console".</summary>
    public static readonly Role ConsoleRole = new("console");

    /// <summary>The roles of the two boxes, spoken "input" and
    /// "output". "Output" says it all: a transcript is read-only and
    /// many lines by nature, so the role implies both and neither is
    /// spoken on it.</summary>
    public static readonly Role InputRole = new("input");
    public static readonly Role OutputRole = new("output", Fields.ReadOnly, Fields.Multiline);

    private readonly List<string> _history = new();
    private int _historyCursor;
    private string _draft = "";

    public ConsolePane(IWidgetContainer parent, string? name = null)
        : base(parent, name, ConsoleRole)
    {
        Input = new InputBox(this);
        Output = new OutputBox(this);
        // A key forwarded from the output runs the input's editor; its
        // echo and answers must be heard from the output, so the input
        // speaks through the pane both boxes live in.
        Input.SpeaksThrough = this;
    }

    /// <summary>The line being composed.</summary>
    public EditBox Input { get; }

    /// <summary>The transcript. Read-only to the user; the program
    /// writes it through <see cref="Append"/>.</summary>
    public EditBox Output { get; }

    /// <summary>Remove ANSI escape sequences (CSI and OSC) from appended
    /// text. On by default.</summary>
    public bool StripAnsi { get; set; } = true;

    /// <summary>Drop blank lines from appended text. On by default.</summary>
    public bool StripBlankLines { get; set; } = true;

    /// <summary>Raise every key on <see cref="RawInput"/> instead of
    /// interpreting it. Off by default.</summary>
    public bool RawMode { get; set; }

    /// <summary>Ctrl plus a letter in the input is the program's,
    /// raised on <see cref="RawInput"/>, with the input's clipboard
    /// moved to Ctrl+Shift. Off by default: the input's control keys
    /// are then the editor's own, and unclaimed ones pass on.</summary>
    public bool ControlMode { get; set; }

    /// <summary>Keys the host owns, which the pane leaves alone in every
    /// mode so they reach it: a program sets this to the shell's
    /// answer (closing the app, going home, the palette, a global
    /// command). Null claims nothing.</summary>
    public Func<KeyCombo, bool>? HostClaims { get; set; }

    /// <summary>A line was entered. Raised after dispatch settles.</summary>
    public event Action<string>? Submitted;

    /// <summary>A key the pane did not interpret: Ctrl plus a letter in
    /// <see cref="ControlMode"/>, everything in <see cref="RawMode"/>. Raised after
    /// dispatch settles, with the logical input as SRUI delivered it -
    /// the character for typing, the combo for the rest.</summary>
    public event Action<InputEvent>? RawInput;

    /// <summary>The lines entered so far, oldest first. A blank line
    /// is not one of them.</summary>
    public IReadOnlyList<string> History => _history;

    /// <summary>Keep submitted lines for recall. Disable while the
    /// server owns echo (for example, during password entry).</summary>
    public bool RecordHistory { get; set; } = true;

    /// <summary>Append text to the transcript, split into lines,
    /// stripped per <see cref="StripAnsi"/> and
    /// <see cref="StripBlankLines"/>, and spoken one line per utterance
    /// unless <paramref name="speak"/> is false. The output's cursor
    /// follows when the output is not focused, or when it is and the
    /// cursor was on the last line with nothing selected.</summary>
    public void Append(string text, bool speak = true)
    {
        if (StripAnsi)
            text = Ansi.Replace(text, "");
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var atEnd = !Output.IsFocused
            || (Output.Selection is null
                && Output.Text.IndexOf('\n', Output.CursorPosition) < 0);
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (StripBlankLines && line.Length == 0)
                continue;
            var end = Output.Length;
            Output.ReplaceRange(end, end, end == 0 ? line : "\n" + line);
            // Program output, heard wherever the user is in the app -
            // an announcement of the app's, not the pane's.
            if (speak && line.Length != 0)
                App.Announce(line);
        }
        if (atEnd)
        {
            // The lines were spoken above (or deliberately not); the
            // cursor following them is not news.
            Output.CursorPosition = Output.Length;
            Output.Suppress(Fields.Value, Fields.SelectedText);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex Ansi = new(
        @"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    // ── Input handling shared by both boxes ──

    /// <summary>Handle an input on behalf of either box. True when the
    /// pane took it; false hands it to the box's own editor.</summary>
    private bool Handle(in InputEvent input, bool fromOutput)
    {
        if (HostClaims is { } host && KeyCombo.FromInput(input) is { } combo && host(combo))
            return false;
        if (RawMode)
        {
            // The input hands over everything; the output keeps its
            // review keys and hands over what it would have forwarded.
            if (!fromOutput || IsForwardable(input))
            {
                Raise(input);
                return true;
            }
            return false;
        }
        switch (input.Kind)
        {
            // In ControlMode, Ctrl plus a letter in the input belongs
            // to the program; everywhere else it is the editor's own.
            // The shifted letters bring the editor's own back.
            case InputKind.Copy or InputKind.Cut or InputKind.Paste
                or InputKind.SelectAll or InputKind.Undo or InputKind.Redo:
                if (fromOutput || !ControlMode)
                    return false;
                Raise(input);
                return true;
            case InputKind.RawKey when ControlMode && !fromOutput && IsControlLetter(input, out var control):
                if (App.KeyboardConvention == KeyboardConvention.Mac)
                {
                    Raise(input);
                    return true;
                }
                if (control.Shift && control.Key.IsChar(out var letter)
                    && letter is 'c' or 'x' or 'v' or 'a')
                {
                    var own = letter switch
                    {
                        'c' => InputKind.Copy,
                        'x' => InputKind.Cut,
                        'v' => InputKind.Paste,
                        _ => InputKind.SelectAll,
                    };
                    return ((InputBox)Input).Edit(InputEvent.Simple(own));
                }
                Raise(input);
                return true;
            case InputKind.Activate:
                Submit();
                return true;
            case InputKind.MoveUp or InputKind.MoveLineUp when !fromOutput:
                Recall(-1);
                return true;
            case InputKind.MoveDown or InputKind.MoveLineDown when !fromOutput:
                Recall(+1);
                return true;
            // A forwarded key runs the input's own editor, exactly as
            // if typed there: same insertion, same echo, same noops.
            case InputKind.TypeChar or InputKind.DeleteBackward when fromOutput:
                return ((InputBox)Input).Edit(input);
            default:
                return false;
        }
    }

    /// <summary>Keys the output forwards to the input rather than
    /// reviewing with: bare typing, Backspace, Enter. Nothing with a
    /// modifier.</summary>
    private static bool IsForwardable(in InputEvent input) => input.Kind is
        InputKind.TypeChar or InputKind.DeleteBackward or InputKind.Activate;

    /// <summary>Ctrl (not Alt) plus a letter, arriving raw because the
    /// mapper had no meaning for it - the shifted ones, and any letter
    /// outside the editing set. Under the Mac convention, the Control
    /// key (a combo's Win) plus a letter, without Command or Option.</summary>
    private bool IsControlLetter(in InputEvent input, out KeyCombo combo)
    {
        combo = default;
        if (input.Kind != InputKind.RawKey || KeyCombo.FromInput(input) is not { } c)
            return false;
        var control = App.KeyboardConvention == KeyboardConvention.Mac
            ? c is { Win: true, Ctrl: false, Alt: false }
            : c is { Ctrl: true, Alt: false };
        if (!control)
            return false;
        combo = c;
        return c.Key.IsChar(out var letter) && char.IsAsciiLetter(letter);
    }

    private void Raise(InputEvent input) => Post(() => RawInput?.Invoke(input));

    /// <summary>Submit the composed line without retaining it in command
    /// history. The receiver still owns transcript echoing.</summary>
    public void SubmitWithoutHistory() => Submit(remember: false);

    /// <summary>Discard the draft and its undo history without speech.</summary>
    public void ClearInput()
    {
        _historyCursor = _history.Count;
        _draft = "";
        Input.Text = "";
        Input.Suppress(Fields.Value);
    }

    private void Submit(bool remember = true)
    {
        var line = Input.Text;
        if (remember && RecordHistory && !string.IsNullOrWhiteSpace(line) && (_history.Count == 0 || _history[^1] != line))
            _history.Add(line);
        ClearInput();
        Post(() => Submitted?.Invoke(line));
    }

    /// <summary>Move through the entered lines; past the newest is the
    /// draft that was being typed. Speaks the recalled line as a new
    /// value; at either end, the edge and the line it is on, as any
    /// text box does.</summary>
    private void Recall(int step)
    {
        if (!RecordHistory)
            return;
        var target = _historyCursor + step;
        if (target < 0 || target > _history.Count)
        {
            var text = Input.Text;
            Promulgate(new AccessibilityEvent.TextNav(
                Input, "", text.Length == 0 ? "blank" : text,
                step < 0 ? NavGranularity.LineUp : NavGranularity.LineDown,
                step < 0 ? Boundary.Top : Boundary.Bottom));
            return;
        }
        if (_historyCursor == _history.Count)
            _draft = Input.Text;
        _historyCursor = target;
        Input.Text = target == _history.Count ? _draft : _history[target];
    }

    private sealed class InputBox : EditBox
    {
        private readonly ConsolePane _pane;

        public InputBox(ConsolePane pane) : base(pane, null)
        {
            _pane = pane;
            Role = InputRole;
            SelectAllOnFocus = false;
        }

        protected override bool OnInput(in InputEvent input) =>
            _pane.Handle(input, fromOutput: false) || base.OnInput(input);

        /// <summary>Run an input against the editor itself, bypassing
        /// the pane - the forwarding path and the shifted clipboard.</summary>
        public bool Edit(in InputEvent input) => base.OnInput(input);
    }

    private sealed class OutputBox : EditBox
    {
        private readonly ConsolePane _pane;

        public OutputBox(ConsolePane pane) : base(pane, null, multiline: true)
        {
            _pane = pane;
            Role = OutputRole;
            ReadOnly = true;
        }

        protected override bool OnInput(in InputEvent input) =>
            _pane.Handle(input, fromOutput: true) || base.OnInput(input);
    }
}
