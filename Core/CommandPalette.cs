using Srui;

namespace Lightspeed.Core;

/// <summary>
/// The command palette: filter lists over what the user can do right
/// now - the focused widget's commands (if it carries any), the
/// active app's commands, and every other app's global commands,
/// labeled with their source. Ownership is the visibility rule: a
/// dialog covering a widget hides that widget's commands with it,
/// while app commands show through any layer. An "All" list comes
/// first; each category is its own list after it, in the shared
/// category order, and every list carries a dialog-mnemonic Alt+letter
/// jump (first free letter of its name). Lines read "name,
/// unavailable, bindings, from app, description" - identity first,
/// prose last, so a listening user can tune out early. Commands about
/// where the user is (<see cref="Command.Here"/>) come first in All,
/// and have a list of their own, "Here", after it. Opens on a clean
/// Alt tap, the shell's palette combo, the Applications key, or
/// Shift+F10, the same palette each way.
/// </summary>
public static partial class CommandPalette
{
    /// <summary>The palette's category display order: these first, in
    /// this order, anything else alphabetically after.</summary>
    private static readonly string[] CategoryOrder =
    {
        "File", "Edit", "Selection", "Navigation", "Sort",
        "Playback", "FX", "FX Presets", "Playlist", "Playlists", "Opened Files",
    };

    private sealed partial class CommandItem : Element
    {
        public required Command Command { get; init; }

        /// <summary>The app the command executes in when it is not the
        /// one the palette opened on - the "from X" entries.</summary>
        public HostedApp? OtherApp { get; init; }

        /// <summary>A binding as the palette and the bind dialog say
        /// it: the combo, then "system-wide" after one the OS holds.</summary>
        public string Describe(KeyCombo combo) =>
            Command.SystemBindings.Contains(combo)
                ? $"{combo.DisplayName()} system-wide"
                : combo.DisplayName();

        [Field]
        public string Value
        {
            get
            {
                var parts = new List<string> { Command.DisplayName };
                if (!Command.IsEnabled)
                    parts.Add("unavailable");
                parts.AddRange(Command.Bindings.Select(Describe));
                if (OtherApp is { } other)
                    parts.Add($"from {other.Name}");
                if (Command.Description is { } description)
                    parts.Add(description);
                return string.Join(", ", parts);
            }
        }
    }

    /// <summary>Typing filters (the default fuzzy match over the line);
    /// Enter runs the selection; Ctrl+Space rebinds it.</summary>
    private sealed class PaletteList : FilterListBox<CommandItem>
    {
        public event Action<CommandItem>? ItemActivated;
        public event Action<CommandItem>? BindRequested;

        public PaletteList(IWidgetContainer parent, string name, IReadOnlyList<CommandItem> items)
            : base(parent, name, items)
        {
        }

        protected override bool OnInput(in InputEvent input)
        {
            if (input.Kind == InputKind.Activate && SelectedItem is { } activated)
            {
                Post(() => ItemActivated?.Invoke(activated));
                return true;
            }
            if (input.Is(SystemCombos.Mark(App.KeyboardConvention)) && SelectedItem is { } selected)
            {
                Post(() => BindRequested?.Invoke(selected));
                return true;
            }
            return base.OnInput(input);
        }

        public override bool ReservesKey(KeyCombo combo) =>
            combo == SystemCombos.Mark(App.KeyboardConvention) || base.ReservesKey(combo);
    }

    public static void Push(Shell shell)
    {
        if (shell.Palette is not null || shell.Active is not { } active)
            return;
        var app = active.App;

        var items = new List<CommandItem>();
        if (app.FocusedWidget is ICommandOwner owner)
            items.AddRange(owner.Commands.Commands
                .Select(command => new CommandItem { Command = command }));
        if (shell.AppCommandsOf(active) is { } appCommands)
            items.AddRange(appCommands.Commands
                .Select(command => new CommandItem { Command = command }));
        foreach (var (hosted, commands) in shell.GlobalSources())
            items.AddRange(commands.Commands
                .Where(command => command.Scope == CommandScope.Global)
                .Select(command => new CommandItem { Command = command, OtherApp = hosted }));
        // One Go Here per other running task - the palette as a fuzzy
        // task switcher. The command is the program's shell-owned one
        // (that is what a rebind binds); activation targets the entry's
        // exact instance rather than the command's MRU jump.
        foreach (var hosted in shell.RecentInstances())
            if (shell.DefinitionOf(hosted) is { } definition
                && shell.GoHereFor(definition.Name) is { } goHere)
                items.Add(new CommandItem { Command = goHere, OtherApp = hosted });
        if (items.Count == 0)
        {
            app.Announce("No commands here");
            return;
        }

        // No title label: the opening announcement reads the All list
        // directly - the palette is self-evident.
        var dialog = app.OpenDialog();
        shell.Palette = dialog;
        dialog.Closed += () => shell.Palette = null;

        void Activate(CommandItem item)
        {
            if (!item.Command.IsEnabled)
            {
                app.Announce($"{item.Command.Name} is unavailable");
                return;
            }
            // Execute first, close second: the restore then reads what
            // the command changed, and a dialog the command pushes
            // defers the palette's close until it dies (the cascade).
            if (item.OtherApp is not { } other)
                item.Command.Execute();
            else if (item.Command.Name == Shell.GoHereName)
                shell.Activate(other);
            else
                Shell.RunInBackground(other, item.Command.Execute);
            dialog.Close();
        }

        void RequestBind(CommandItem item) =>
            PushBindDialog(shell, app, item, items);

        // What is about where the user is goes first: at the top of All,
        // where the unfiltered list starts (a typed filter ranks it with
        // the rest), and in a list of its own.
        var here = items.Where(item => item.Command.IsHere).ToList();
        if (here.Count > 0)
            items = here.Concat(items.Where(item => !here.Contains(item))).ToList();

        var taken = new HashSet<char>();
        AddList(dialog, "All", items, Activate, RequestBind, taken);
        if (here.Count > 0)
            AddList(dialog, "Here", here, Activate, RequestBind, taken);
        foreach (var category in CategoriesOf(items))
            AddList(dialog, category,
                items.Where(item => item.Command.Category == category).ToList(),
                Activate, RequestBind, taken);

        dialog.AnnounceOpened();
    }

    private static void AddList(
        Dialog dialog, string name, IReadOnlyList<CommandItem> items,
        Action<CommandItem> activate, Action<CommandItem> requestBind, HashSet<char> taken)
    {
        var list = new PaletteList(dialog, name, items);
        list.ItemActivated += activate;
        list.BindRequested += requestBind;
        // Alt+letter jumps between the lists, dialog-mnemonic style:
        // the first ascii letter of the name not already claimed (a
        // name with none left gets no shortcut).
        foreach (var raw in name)
        {
            var letter = char.ToLowerInvariant(raw);
            if (letter is < 'a' or > 'z' || !taken.Add(letter))
                continue;
            list.AddShortcut(KeyCombo.WithAlt(Key.Char(letter)));
            break;
        }
    }

    /// <summary>The categories present, ranked by the shared order and
    /// alphabetically beyond it.</summary>
    private static IEnumerable<string> CategoriesOf(IEnumerable<CommandItem> items) =>
        items.Select(item => item.Command.Category)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(category =>
            {
                var rank = Array.IndexOf(CategoryOrder, category);
                return rank < 0 ? int.MaxValue : rank;
            })
            .ThenBy(category => category, StringComparer.Ordinal);

    /// <summary>
    /// The bind dialog: press a combo and it lands instantly - added
    /// to the command's bindings, or removed if it was already there
    /// (the toggle is how one of several bindings comes off). Reserved
    /// combos are refused aloud and the dialog stays for another try.
    /// A combo bound elsewhere confirms first: a conflict inside the
    /// same app moves the combo; one with another app's global command
    /// can coexist, so yes means both keep it. A global command's
    /// dialog carries a "System-wide" check: ticked, the captured
    /// combo is also registered with the OS and fires from any program
    /// (CLAUDE.md section 4.10); the toggle that removes a binding
    /// removes its registration with it. Buttons cover the rest:
    /// unbind everything, and reset to the code default. Changes land
    /// everywhere at once and persist immediately.
    /// </summary>
    private static void PushBindDialog(
        Shell shell, SruiApp app, CommandItem target, IReadOnlyList<CommandItem> pool)
    {
        var command = target.Command;
        var identity = command.Identity;
        var dialog = app.OpenDialog();
        var current = command.Bindings.Count > 0
            ? $"Currently {string.Join(", ", command.Bindings.Select(target.Describe))}."
            : "Currently unbound.";
        _ = new Label(dialog, $"Bind {command.Name}. {current}");
        var field = new ShortcutField(dialog, "New shortcut") { Echo = false };
        // Only a global command can answer from anywhere; a local one
        // has no instance to reach when the user is in another program.
        var systemWide = command.Scope == CommandScope.Global
            ? new CheckBox(dialog, "System-wide")
            : null;

        void Finish(string announcement)
        {
            dialog.Close();
            app.Announce(announcement);
        }

        // The field captures without echo (the dialog narrates); a
        // refused capture is put back to blank, and that the user hears.
        void Clear()
        {
            field.Combo = null;
            field.Reread(Fields.Value);
        }

        void Add(KeyCombo captured)
        {
            var system = systemWide is { Checked: true };
            shell.Bindings.SetOverride(
                identity, command.Bindings.Append(captured).ToList(),
                system ? command.SystemBindings.Append(captured).ToList() : command.SystemBindings);
            var bound = system
                ? $"Bound {command.Name} to {captured.DisplayName()} system-wide"
                : $"Bound {command.Name} to {captured.DisplayName()}";
            // A combo shared with widget shortcuts binds, with the
            // caution said: the binding is where the user will hear it.
            Finish(captured.CautionReason is { } caution ? $"{bound}; {caution}" : bound);
        }

        field.Changed += () =>
        {
            if (field.Combo is not { } captured)
                return;
            if (command.Bindings.Contains(captured))
            {
                shell.Bindings.SetOverride(
                    identity, command.Bindings.Where(c => c != captured).ToList(),
                    command.SystemBindings.Where(c => c != captured).ToList());
                Finish($"{captured.DisplayName()} unbound from {command.Name}");
                return;
            }
            if (shell.ReservedReasonFor(app, captured) is { } reason)
            {
                app.Announce($"{captured.DisplayName()} is {reason}");
                Clear();
                return;
            }
            var conflict = pool.FirstOrDefault(other =>
                !ReferenceEquals(other, target) && other.Command.BindsCombo(captured));
            if (conflict is null)
            {
                Add(captured);
                return;
            }
            if (conflict.OtherApp is { } otherApp)
            {
                // Another app's global: both can hold the combo - the
                // active app's own commands win while the user is in it.
                app.Confirm(
                    $"{captured.DisplayName()} is also bound to {conflict.Command.Name} " +
                    $"from {otherApp.Name}. Bind anyway?",
                    onYes: () => Add(captured),
                    onNo: Clear);
                return;
            }
            if (!conflict.Command.Bindings.Contains(captured))
            {
                // The clash is with a fixed extra binding (a media
                // key) - it cannot move, so binding means sharing.
                app.Confirm(
                    $"{captured.DisplayName()} is also bound to {conflict.Command.Name}. " +
                    "Bind anyway?",
                    onYes: () => Add(captured),
                    onNo: Clear);
                return;
            }
            app.Confirm(
                $"{captured.DisplayName()} is bound to {conflict.Command.Name}. " +
                $"Move it to {command.Name}?",
                onYes: () =>
                {
                    shell.Bindings.SetOverride(
                        conflict.Command.Identity,
                        conflict.Command.Bindings.Where(c => c != captured).ToList(),
                        conflict.Command.SystemBindings.Where(c => c != captured).ToList());
                    Add(captured);
                },
                onNo: Clear);
        };

        var unbind = new Button(dialog, "Unbind All") { Disabled = command.Bindings.Count == 0 };
        unbind.Activated += () =>
        {
            shell.Bindings.SetOverride(identity, Array.Empty<KeyCombo>());
            Finish($"Unbound {command.Name}");
        };
        var reset = new Button(dialog, "Reset to Default")
        {
            Disabled = !shell.Bindings.HasOverride(identity),
        };
        reset.Activated += () =>
        {
            shell.Bindings.RemoveOverride(identity);
            Finish(command.Binding is { } fallback
                ? $"Reset {command.Name} to {fallback.DisplayName()}"
                : $"Reset {command.Name}, unbound by default");
        };
        dialog.AnnounceOpened();
    }
}
