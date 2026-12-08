using Srui;

namespace Lightspeed.Core;

/// <summary>Whether a command is reachable only inside its owning app
/// (Local) or from anywhere (Global): a global command surfaces in
/// every palette, labeled with its app, and its combos fire from any
/// app, executing in the owner without switching to it.</summary>
public enum CommandScope
{
    Local,
    Global,
}

/// <summary>
/// What names a command for binding purposes: scope, the owning set's
/// namespace, and the command name. The owner is a widget family
/// ("Files" for every directory pane, wherever it is hosted) or a
/// program name for app commands - so a rebind follows the widget
/// across hosts while "Play" in one program stays distinct from
/// "Play" in another.
/// </summary>
public readonly record struct CommandIdentity(CommandScope Scope, string Owner, string Name);

/// <summary>
/// A user-invokable action: a name, a palette category, key bindings,
/// and what it does. Commands are the unit the palette lists and the
/// bind flow rebinds. Ownership is by containment - a command in a
/// widget's set is that widget's (it dies with the widget's
/// reachability); a command in an app's set is the app's. Disabled
/// commands stay listed but refuse their key.
/// </summary>
public sealed class Command
{
    public required string Name { get; init; }

    /// <summary>What the palette says for the command, asked each time
    /// it is listed - a toggle saying what it will do ("Turn on do not
    /// disturb"). Null says <see cref="Name"/>, which stays the identity
    /// bindings key on whatever this says.</summary>
    public Func<string>? Label { get; init; }

    /// <summary>The palette's words for the command.</summary>
    public string DisplayName => Label?.Invoke() ?? Name;

    /// <summary>The palette section this command files under.</summary>
    public required string Category { get; init; }

    public string? Description { get; init; }

    /// <summary>Global commands must live in an app-owned set - a
    /// widget's reachability cannot gate an anywhere-command.</summary>
    public CommandScope Scope { get; init; } = CommandScope.Local;

    /// <summary>The code-default binding - what the command ships with
    /// and what Reset restores.</summary>
    public KeyCombo? Binding { get; init; }

    /// <summary>Further code-default bindings alongside <see
    /// cref="Binding"/> - a command that ships with two real shortcuts
    /// (an old key kept for muscle memory, a new one taking over) lists
    /// the rest here. Unlike <see cref="ExtraBindings"/> these are
    /// ordinary members of <see cref="Bindings"/>: shown in the
    /// palette, and replaced together with the rest of the set by a
    /// user rebind (<see cref="CommandBindings"/> already rebinds a
    /// command to any number of combos at once - this is the missing
    /// way to ship more than one as the default).</summary>
    public IReadOnlyList<KeyCombo> DefaultBindings { get; init; } = Array.Empty<KeyCombo>();

    /// <summary>The code-default system-wide binding: a combo the shell
    /// registers with the OS so the command fires wherever keyboard
    /// focus is (SRUI's <see cref="ISystemHotkeys"/>). Exclusive across
    /// the session, so ship one only where it is obviously right, from
    /// the range the OS leaves free (Win+Alt). It is a binding too: a
    /// system combo is in <see cref="Bindings"/> as well as
    /// <see cref="SystemBindings"/>. Global commands only.</summary>
    public KeyCombo? SystemBinding { get; init; }

    /// <summary>The combos that invoke the command right now: the code
    /// default until a user override replaces the whole list. Managed
    /// by <see cref="CommandBindings"/>; owners read, never write.</summary>
    public IReadOnlyList<KeyCombo> Bindings { get; internal set; } = Array.Empty<KeyCombo>();

    /// <summary>The subset of <see cref="Bindings"/> the user wants to
    /// fire from anywhere in Windows. The shell registers these with
    /// the OS while the command can answer. Managed like
    /// <see cref="Bindings"/>.</summary>
    public IReadOnlyList<KeyCombo> SystemBindings { get; internal set; } = Array.Empty<KeyCombo>();

    /// <summary>Additional fixed combos that invoke the command (media
    /// keys beside a keyboard binding). Not user-editable and not
    /// shown in the palette - for a second real, rebindable shortcut,
    /// use <see cref="DefaultBindings"/> instead.</summary>
    public IReadOnlyList<KeyCombo> ExtraBindings { get; init; } = Array.Empty<KeyCombo>();

    public required Action Execute { get; init; }
    public Func<bool>? Enabled { get; init; }

    public bool IsEnabled => Enabled?.Invoke() ?? true;

    /// <summary>Whether the command is about where the user is right
    /// now - the wavetable editor's command while the cursor is on a
    /// wavetable - asked each time the palette opens. The palette lists
    /// such commands first, in a list of their own ("Here") and at the
    /// top of All while nothing is typed; a typed filter ranks them as
    /// it ranks everything. However the palette was opened, it is the
    /// same palette. Null is never.</summary>
    public Func<bool>? Here { get; init; }

    public bool IsHere => Here?.Invoke() ?? false;

    /// <summary>Identity within the set that owns this command; set
    /// when the command is added.</summary>
    public CommandIdentity Identity { get; internal set; }

    internal void ResetBindingsToDefault()
    {
        var defaults = new List<KeyCombo>();
        if (Binding is { } binding)
            defaults.Add(binding);
        foreach (var extra in DefaultBindings)
            if (!defaults.Contains(extra))
                defaults.Add(extra);
        if (SystemBinding is { } system && !defaults.Contains(system))
            defaults.Add(system);
        Bindings = defaults.ToArray();
        SystemBindings = SystemBinding is { } sys ? new[] { sys } : Array.Empty<KeyCombo>();
    }

    internal bool Matches(in InputEvent input)
    {
        foreach (var combo in Bindings)
            if (input.Is(combo))
                return true;
        foreach (var extra in ExtraBindings)
            if (input.Is(extra))
                return true;
        return false;
    }

    internal bool BindsCombo(KeyCombo combo) =>
        Bindings.Contains(combo) || ExtraBindings.Contains(combo);
}

/// <summary>Implemented by widgets that carry commands. The palette
/// gathers from the focused widget through this - a widget's commands
/// are visible exactly while the widget is reachable.</summary>
public interface ICommandOwner
{
    CommandSet Commands { get; }
}

/// <summary>An ordered command collection with key dispatch, named
/// for identity: commands added here bind under (scope, owner, name).
/// Owners call <see cref="TryHandle"/> from their input path and fold
/// <see cref="Reserves"/> into ReservesKey so bind dialogs see the
/// claims.</summary>
public sealed class CommandSet
{
    private readonly List<Command> _commands = new();
    private readonly CommandBindings? _bindings;

    /// <summary>The identity namespace for commands in this set - a
    /// widget family ("Files") or a program name.</summary>
    public string Owner { get; }

    public CommandSet(string owner = "")
    {
        Owner = owner;
    }

    /// <summary>A set whose commands take the user's binding overrides
    /// as they are added, and follow later rebinds live.</summary>
    public CommandSet(CommandBindings? bindings, string owner)
    {
        Owner = owner;
        _bindings = bindings;
        bindings?.Attach(this);
    }

    public IReadOnlyList<Command> Commands => _commands;

    /// <summary>Advances when the membership changes - the shell's
    /// hotkey table polls it rather than subscribing (section 4.7).</summary>
    public long Version { get; private set; }

    public Command Add(Command command)
    {
        command.Identity = new CommandIdentity(command.Scope, Owner, command.Name);
        command.ResetBindingsToDefault();
        _bindings?.ApplyTo(command);
        _commands.Add(command);
        Version++;
        return command;
    }

    /// <summary>Drop every command - for owners whose set has a
    /// dynamic tail (one command per saved playlist) and rebuilds.</summary>
    public void Clear()
    {
        _commands.Clear();
        Version++;
    }

    /// <summary>Runs the first enabled command bound to the input.
    /// A disabled command's combo falls through untouched.</summary>
    public bool TryHandle(in InputEvent input)
    {
        foreach (var command in _commands)
        {
            if (!command.Matches(input))
                continue;
            if (!command.IsEnabled)
                continue;
            command.Execute();
            return true;
        }
        return false;
    }

    /// <summary>Runs the first enabled global command bound to the
    /// input - the cross-app dispatch path, which must not trip over
    /// the owner's local commands.</summary>
    public bool TryHandleGlobal(in InputEvent input)
    {
        foreach (var command in _commands)
        {
            if (command.Scope != CommandScope.Global)
                continue;
            if (!command.Matches(input) || !command.IsEnabled)
                continue;
            command.Execute();
            return true;
        }
        return false;
    }

    public bool Reserves(KeyCombo combo) =>
        _commands.Any(command => command.BindsCombo(combo));

    /// <summary>Whether a global command binds the combo - what
    /// <see cref="TryHandleGlobal"/> would act on, asked without acting.</summary>
    public bool BindsGlobal(KeyCombo combo) =>
        _commands.Any(command => command.Scope == CommandScope.Global && command.BindsCombo(combo));
}

/// <summary>The range a system-wide binding ships from: the one the OS
/// leaves almost empty. Windows+Alt on Windows. Under the Mac convention
/// Windows+Alt would be Control+Option, which is VoiceOver's own key, and
/// Command+Option holds the Finder's search window and more, so there it
/// is Shift+Command+Option.</summary>
public static class SystemCombos
{
    public static KeyCombo Launcher(Key key, KeyboardConvention convention) =>
        convention == KeyboardConvention.Mac
            ? new KeyCombo(key, Ctrl: true, Alt: true, Shift: true)
            : KeyCombo.WinAlt(key);

    /// <summary>Marking an entry, or binding the command under the
    /// palette's cursor: Ctrl+Space, which under the Mac convention is
    /// Command+Space, Spotlight's, so there it is Control+Space.</summary>
    public static KeyCombo Mark(KeyboardConvention convention) =>
        convention == KeyboardConvention.Mac ? KeyCombo.WithWin(Key.Space) : KeyCombo.WithCtrl(Key.Space);

    /// <summary>Quit Lightspeed: Ctrl+Shift+Q, which under the Mac
    /// convention is Command+Shift+Q, macOS's Log Out, so there it is
    /// Command+Option+Q.</summary>
    public static KeyCombo Quit(KeyboardConvention convention) =>
        convention == KeyboardConvention.Mac
            ? new KeyCombo(Key.Char('q'), Ctrl: true, Alt: true, Shift: false)
            : KeyCombo.CtrlShift(Key.Char('q'));
}
