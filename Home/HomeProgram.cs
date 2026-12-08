using Lightspeed.Core;
using Lightspeed.Files;
using Srui;

[assembly: ProgramAssembly(typeof(Lightspeed.Home.HomeEntry))]

namespace Lightspeed.Home;

/// <summary>
/// Home - the shell root: the launcher and task switcher. It is never
/// listed (it is where listing happens) and never closes. The search
/// hub fronts everything (programs, recent and frequent paths, taught
/// picks - the filesystem when the index arrives); picking a result
/// teaches the query so the same ask surfaces it first next time. The
/// programs and tasks lists behind it are the browsable fallbacks.
/// </summary>
public sealed class HomeEntry : IProgramEntry
{
    /// <inheritdoc/>
    public IEnumerable<ProgramDefinition> Programs(ProgramServices services) =>
        new[] { HomeProgram.Create(services.Index) };
}

public static partial class HomeProgram
{
    /// <summary>Home's registration. The index feeds filesystem search
    /// and readiness announcements; without one, the hub searches
    /// programs and history only.</summary>
    public static ProgramDefinition Create(FileIndexService? index = null) => Definition(
        index,
        index is null
            ? Array.Empty<IStreamingSearchProvider>()
            : new IStreamingSearchProvider[] { new FilesystemSearchProvider(index) });

    /// <summary>The test seam: arbitrary streaming sources.</summary>
    internal static ProgramDefinition CreateWithStreaming(
        IReadOnlyList<IStreamingSearchProvider> streaming) => Definition(null, streaming);

    private static ProgramDefinition Definition(
        FileIndexService? index, IReadOnlyList<IStreamingSearchProvider> streaming) => new()
    {
        Name = "Home",
        UserVisible = false,
        Closable = false,
        SingleInstance = true,
        SettingsKey = HomeSettings.Key,
        Capabilities = new Capability[]
        {
            new Capability.DeclaresSettings(shell => new[] { HomeSettings.TaskOrderChoice(shell) }),
        },
        Build = context => Build(context, index, streaming),
    };

    private static void Build(
        ProgramContext context,
        FileIndexService? index,
        IReadOnlyList<IStreamingSearchProvider> streaming)
    {
        var shell = context.Shell;
        var app = context.App;

        // The session is built from the registry, so it is rebuilt
        // when the registry changes (RefreshPrograms, below): a
        // provider from a reloaded program's old assembly must not
        // outlive it.
        SearchSession BuildSession()
        {
            // Provider order is dedup precedence (the first claimant of
            // a key owns it): the SearchPrecedence ladder, highest
            // first, stable within a rung.
            var ranked = new List<(int Precedence, ISearchProvider Provider)>
            {
                (SearchPrecedence.Learned, new LearnedProvider(
                    shell.Learned, shell.Definitions, startMenu: shell.StartMenu)),
                (SearchPrecedence.Programs, new ProgramProvider(shell.Definitions, shell.Recency)),
                (SearchPrecedence.Programs, new StartMenuProvider(shell.StartMenu, shell.Recency)),
                (SearchPrecedence.Recents, new RecentProvider(shell.Recency)),
                (SearchPrecedence.Recents, new FrequentProvider(shell.Recency)),
            };
            foreach (var definition in shell.Definitions)
                foreach (var contributed in definition.Capabilities
                    .OfType<Capability.ContributesSearch>())
                    ranked.Add((contributed.Precedence, contributed.Factory(shell)));
            var providers = ranked
                .OrderByDescending(entry => entry.Precedence)
                .Select(entry => entry.Provider)
                .ToList();

            var streamers = new List<IStreamingSearchProvider>(streaming);
            foreach (var definition in shell.Definitions)
                foreach (var contributed in definition.Capabilities
                    .OfType<Capability.ContributesStreamingSearch>())
                    streamers.Add(contributed.Factory(shell));
            var built = new SearchSession(providers, streamers);
            built.Warning += app.Announce;
            return built;
        }

        var hub = new SearchList(app, "Search", BuildSession());
        hub.AddShortcut(KeyCombo.WithAlt(Key.Char('s')));
        // Quick Search: from anywhere - another program, or with the
        // system-wide default, another window - to Home with an empty
        // search box under the cursor. Ctrl+Shift+H goes home where the
        // user left it; this one goes home to search. The jump is a
        // task switch through the shell, which is what brings the
        // window forward when the press came from outside it.
        context.AppCommands.Add(new Command
        {
            Name = "Quick Search",
            Category = "Navigation",
            Description = "Go home and search",
            Scope = CommandScope.Global,
            Binding = KeyCombo.CtrlShift(Key.Char('f')),
            SystemBinding = SystemCombos.Launcher(Key.Space, context.Hosted.App.KeyboardConvention),
            Execute = () =>
            {
                hub.Reset();
                shell.Activate(context.Hosted, SwitchAnnouncement.FocusOnly);
                hub.Focus();
            },
        });
        // The window alone: forward from another program, the user left
        // in whatever task they were in. Bound by the user, system-wide,
        // if they want it; pressed inside the window it does nothing.
        context.AppCommands.Add(new Command
        {
            Name = "Bring Lightspeed Forward",
            Category = "Navigation",
            Description = "Bring the Lightspeed window to the front, where you left it",
            Scope = CommandScope.Global,
            Execute = shell.ComeForward,
        });
        // Quitting for certain, whatever closing the window is set to
        // do: with Alt+F4 hiding in the system tray, this is the way
        // out.
        context.AppCommands.Add(new Command
        {
            Name = "Quit Lightspeed",
            Category = "Navigation",
            Description = "Close every program and quit, even when closing the window hides it",
            Scope = CommandScope.Global,
            Binding = SystemCombos.Quit(context.Hosted.App.KeyboardConvention),
            Execute = shell.Quit,
        });
        // Cancels any stream still out, which is what lets a worker
        // release the instance. Home does not close in practice; it
        // closes clean all the same.
        context.Hosted.Closed += () => hub.Session.Dispose();
        hub.Activated += () =>
        {
            if (hub.SelectedResult is not { } result)
                return;
            if (result.Action is null)
            {
                app.Announce($"{result.Title} is unavailable");
                return;
            }
            shell.Learned.Learn(hub.Filter, result);
            // Enter that did something leaves a blank box for the next
            // search; one that was refused keeps the query for
            // correction. Focus loss (below) would cover the switches,
            // but not an activation that stays on Home: a download, the
            // install dialog, an external program that did not take
            // the window's focus.
            if (Dispatch(shell, result))
                hub.Reset();
        };
        // The hub also resets when focus truly leaves Home - an
        // in-shell switch backgrounds it, an external launch takes the
        // OS window's focus - so a pick in the Open With chooser comes
        // back to a blank box, while a canceled chooser keeps the query.
        app.FocusLost = hub.Reset;
        // Shift+Enter offers Open With - but only for path-backed
        // results (folders included, so folder-capable programs are
        // listed). A program has no such menu, and an unavailable pick
        // has no target; both say so rather than doing nothing.
        hub.OpenWithRequested += result =>
        {
            switch (result.Action)
            {
                case SearchAction.OpenPath(var path):
                    shell.OpenWithChooser?.Invoke(path, shell.IsDirectory(path));
                    break;
                case null:
                    app.Announce($"{result.Title} is unavailable");
                    break;
                default:
                    app.Announce("Programs do not have an Open With menu");
                    break;
            }
        };

        var programs = new ProgramsList(app, shell.Bindings);
        programs.AddShortcut(KeyCombo.WithAlt(Key.Char('p')));
        // Polled like the task list: the registry changes when a
        // program is dropped, and a list still naming it would keep
        // its definition - and so its assembly - alive. A program
        // that is still there under the same name keeps its item,
        // pointed at the new definition: an update installing while
        // the user is in this list changes nothing they can hear.
        List<ProgramItem> ProgramItems()
        {
            var kept = new Dictionary<string, ProgramItem>(StringComparer.Ordinal);
            foreach (var item in programs.Items)
                kept[item.Definition.Name] = item;
            var items = new List<ProgramItem>();
            foreach (var definition in shell.Definitions)
            {
                if (!definition.UserVisible)
                    continue;
                if (kept.TryGetValue(definition.Name, out var item))
                    item.Definition = definition;
                else
                    item = new ProgramItem(definition, shell.Speech);
                items.Add(item);
            }
            // By name, as the user reads them. The registry's own order
            // is built-ins, then installed programs by package key, which
            // is not the name (Math's key is slate).
            items.Sort((a, b) => string.Compare(
                a.Definition.Name, b.Definition.Name, StringComparison.CurrentCultureIgnoreCase));
            return items;
        }
        programs.Items = ProgramItems();
        var seenDefinitions = shell.DefinitionsVersion;
        void RefreshPrograms()
        {
            if (seenDefinitions == shell.DefinitionsVersion)
                return;
            seenDefinitions = shell.DefinitionsVersion;
            // The list finds its selected item again by identity, so a
            // kept item keeps the cursor wherever it moved to.
            programs.Items = ProgramItems();
            hub.ReplaceSession(BuildSession());
        }
        programs.Activated += () =>
        {
            if (programs.SelectedItem is { } item
                && shell.Spawn(item.Definition.Name, announcement: SwitchAnnouncement.FocusOnly)
                    is not null)
                shell.Recency.TouchLaunch(SearchKeys.ForProgram(item.Definition.Name));
        };

        var tasks = new ListBox<TaskItem>(
            app, "Tasks", Array.Empty<TaskItem>(), activateItems: true);
        tasks.AddShortcut(KeyCombo.WithAlt(Key.Char('t')));
        tasks.Activated += () =>
        {
            if (tasks.SelectedItem is { } item && !item.Hosted.IsClosed)
                shell.Activate(item.Hosted, SwitchAnnouncement.FocusOnly);
        };

        // Names are read live as each item's line, so a refresh is for
        // membership and order - worked out from the host rather than
        // subscribed to: the host outlives every instance, and a
        // handler left in it would keep this one alive (section 4.7).
        // Polled on the pulse below for closes that happen while Home
        // is in front, and on activation so a switch back to Home
        // never shows a list the pulse has not caught up with yet. A
        // task keeps its item, so the cursor stays on it through a
        // reorder; an unchanged order is not set again.
        var taskItems = new Dictionary<HostedApp, TaskItem>(ReferenceEqualityComparer.Instance);
        void RefreshTasks()
        {
            var order = HomeSettings.From(shell.Settings).TaskOrder;
            var wanted = HomeSettings.Ordered(shell.Host, order, context.Hosted).ToList();
            var current = tasks.Items;
            if (current.Count == wanted.Count
                && current.Select(item => item.Hosted).SequenceEqual(wanted, ReferenceEqualityComparer.Instance))
                return;
            foreach (var gone in taskItems.Keys.Where(hosted => hosted.IsClosed).ToList())
                taskItems.Remove(gone);
            tasks.Items = wanted
                .Select(hosted => taskItems.TryGetValue(hosted, out var item)
                    ? item
                    : taskItems[hosted] = new TaskItem(hosted))
                .ToList();
        }
        RefreshTasks();
        context.Hosted.Activated += RefreshTasks;

        var notifications = new NotificationsList(app, shell.Notifications, shell.Bindings);
        notifications.AddShortcut(KeyCombo.WithAlt(Key.Char('n')));
        notifications.Activated += () =>
        {
            if (notifications.SelectedItem is { } item)
                shell.Notifications.Open(item.Posted);
            notifications.Refresh();
        };
        context.Hosted.Activated += notifications.Refresh;
        AddNotificationCommands(context, notifications);

        // The pulse: drain index announcements, keep the task list
        // current, and while a search is streaming, feed arrived
        // batches to the hub.
        var ticker = app.StartTicker(100);
        ticker.Tick += () =>
        {
            if (index is not null)
                foreach (var message in index.DrainAnnouncements())
                    app.Announce(message);
            RefreshTasks();
            RefreshPrograms();
            notifications.Refresh();
            if (hub.Searching)
                hub.PollAndRefresh();
        };
    }

    /// <summary>The commands that reach the notifications from anywhere:
    /// to the list, snoozing the newest without going there, and do
    /// not disturb. The list's own - dismiss, snooze, clear - are the
    /// list's (<see cref="NotificationsList"/>).</summary>
    private static void AddNotificationCommands(ProgramContext context, NotificationsList list)
    {
        var shell = context.Shell;
        var center = shell.Notifications;
        const string category = "Notifications";
        // The first notification under the cursor, or opened when the
        // user chose that on the Settings screen. A task switch through
        // the shell, so the window comes forward from outside it.
        context.AppCommands.Add(new Command
        {
            Name = "Notifications",
            Category = category,
            Description = "Go to the notifications, or open the first",
            Scope = CommandScope.Global,
            SystemBinding = SystemCombos.Launcher(Key.Char('n'), context.Hosted.App.KeyboardConvention),
            Execute = () =>
            {
                list.Refresh();
                if (center.Settings.QuickOpens && list.Items.Count > 0)
                {
                    center.Open(list.Items[0].Posted);
                    list.Refresh();
                    return;
                }
                list.SelectedIndex = 0;
                shell.Activate(context.Hosted, SwitchAnnouncement.FocusOnly);
                list.Focus();
            },
        });
        context.AppCommands.Add(new Command
        {
            Name = "Snooze the newest notification",
            Category = category,
            Description = "Snooze the notification that came in last",
            Scope = CommandScope.Global,
            Execute = () =>
            {
                if (center.Newest is not { } newest)
                {
                    shell.Announce("No notifications");
                    return;
                }
                center.Snooze(newest);
                shell.Announce($"Snoozed {newest.Title}");
            },
        });
        context.AppCommands.Add(new Command
        {
            Name = "Do not disturb",
            Label = () => center.DoNotDisturb ? "Do not disturb on" : "Do not disturb off",
            Category = category,
            Scope = CommandScope.Global,
            Execute = () =>
            {
                center.DoNotDisturb = !center.DoNotDisturb;
                shell.Announce(center.DoNotDisturb ? "On" : "Off");
            },
        });
    }

    /// <summary>Run the result's action; true when it did something,
    /// false when it was refused and the refusal announced. Starting a
    /// program by name is a launch, and counts towards where it ranks
    /// (<see cref="RecencyService.TouchLaunch"/>); a spawn that carries
    /// an argument - a playlist, an article - is that thing's, not the
    /// program's.</summary>
    private static bool Dispatch(Shell shell, SearchResult result)
    {
        switch (result.Action)
        {
            case SearchAction.LaunchApp(var appId):
                if (shell.Opener.LaunchStartMenuApp(appId))
                {
                    shell.Recency.TouchLaunch(SearchKeys.ForApp(appId));
                    return true;
                }
                shell.Announce($"Could not start {result.Title}");
                return false;
            case SearchAction.Spawn(var program, var argument):
                if (shell.Spawn(program, argument, SwitchAnnouncement.FocusOnly) is null)
                    return false;
                if (argument is null)
                    shell.Recency.TouchLaunch(SearchKeys.ForProgram(program));
                return true;
            case SearchAction.OpenPath(var path):
                return shell.OpenPath(path);
            case SearchAction.Install(var program):
                if (shell.InstallRequested is { } install)
                {
                    install(program);
                    return true;
                }
                shell.Announce("Installing is unavailable");
                return false;
            default:
                return false;
        }
    }

    private sealed partial class ProgramItem : Element
    {
        private readonly SpeechSettings _speech;

        public ProgramDefinition Definition { get; set; }

        public ProgramItem(ProgramDefinition definition, SpeechSettings speech)
        {
            Definition = definition;
            _speech = speech;
        }

        /// <summary>The name, and what the program is after it unless
        /// the user has turned descriptions off.</summary>
        [Field]
        public string Value => _speech.ProgramDescriptions && Definition.Tagline is { } tagline
            ? $"{Definition.Name} ({tagline})"
            : Definition.Name;
    }

    /// <summary>The programs, by name. Alt+Space says what the one under
    /// the cursor is, which is how a user who has turned descriptions
    /// off still hears one.</summary>
    private sealed class ProgramsList : ListBox<ProgramItem>, ICommandOwner
    {
        public CommandSet Commands { get; }

        public ProgramsList(IWidgetContainer parent, CommandBindings bindings)
            : base(parent, "Programs", Array.Empty<ProgramItem>(), activateItems: true)
        {
            Commands = new CommandSet(bindings, "Programs");
            Commands.Add(new Command
            {
                Name = "Describe Program",
                Category = "Navigation",
                Description = "Says what the program under the cursor is",
                Binding = KeyCombo.WithAlt(Key.Space),
                Execute = () =>
                {
                    if (SelectedItem is not { } item)
                        Announce("No program");
                    else
                        Announce(item.Definition.Tagline ?? "No description");
                },
            });
        }

        protected override bool OnInput(in InputEvent input) =>
            Commands.TryHandle(input) || base.OnInput(input);

        public override bool ReservesKey(KeyCombo combo) =>
            Commands.Reserves(combo) || base.ReservesKey(combo);
    }

    /// <summary>The notifications: urgent first, then high, then low,
    /// newest first within each. Enter opens one, Delete dismisses it,
    /// Ctrl+S snoozes it, and Shift+Delete clears them all. Typing finds
    /// one by its program's name.
    ///
    /// A line says when its notification is about relative to now -
    /// "2 minutes ago" - so the lines are worked out afresh as the
    /// cursor arrives on them and as it moves, not as the clock does:
    /// a line read live would change under a still cursor, and be
    /// said, every minute.</summary>
    internal sealed class NotificationsList : ListBox<NotificationItem>, ICommandOwner
    {
        private readonly NotificationCenter _center;
        private long _seen = -1;

        public CommandSet Commands { get; }

        public NotificationsList(IWidgetContainer parent, NotificationCenter center, CommandBindings bindings)
            : base(parent, "Notifications", Array.Empty<NotificationItem>(), activateItems: true)
        {
            _center = center;
            Commands = new CommandSet(bindings, "Notifications");
            Commands.Add(new Command
            {
                Name = "Dismiss notification",
                Category = "Notifications",
                Binding = KeyCombo.Plain(Key.Delete),
                Execute = () => Act(_center.Dismiss),
            });
            Commands.Add(new Command
            {
                Name = "Snooze notification",
                Category = "Notifications",
                Binding = KeyCombo.WithCtrl(Key.Char('s')),
                Execute = () => Act(posted =>
                {
                    _center.Snooze(posted);
                    Announce($"Snoozed for {Minutes(_center.Settings.SnoozeMinutes)}");
                }),
            });
            Commands.Add(new Command
            {
                Name = "Clear all notifications",
                Category = "Notifications",
                Binding = KeyCombo.WithShift(Key.Delete),
                Execute = () =>
                {
                    if (Items.Count == 0)
                    {
                        Announce("No notifications");
                        return;
                    }
                    _center.Clear();
                    Announce("Cleared");
                    Refresh();
                },
            });
        }

        private static string Minutes(int minutes) => minutes == 1 ? "1 minute" : $"{minutes} minutes";

        /// <summary>Run a command on the selected notification, then let
        /// the cursor land on the one that takes its place.</summary>
        private void Act(Action<PostedNotification> action)
        {
            if (SelectedItem is not { } item)
            {
                Announce("No notifications");
                return;
            }
            action(item.Posted);
            Refresh();
        }

        /// <summary>Follow the center: the same item for a notification
        /// still there, so the cursor stays on it, and its line worked
        /// out again in case the program updated it.</summary>
        public void Refresh()
        {
            if (_seen == _center.Version)
                return;
            _seen = _center.Version;
            var kept = Items.ToDictionary(item => item.Posted, ReferenceEqualityComparer.Instance);
            Items = _center.Visible
                .Select(posted => kept.TryGetValue(posted, out var item) ? item : new NotificationItem(posted))
                .ToList();
            RefreshLines();
        }

        private void RefreshLines()
        {
            foreach (var item in Items)
                item.Value = _center.Line(item.Posted);
        }

        protected override void OnFocusGained()
        {
            Refresh();
            RefreshLines();
            base.OnFocusGained();
        }

        protected override bool OnInput(in InputEvent input)
        {
            if (Commands.TryHandle(input))
                return true;
            if (input.Kind is InputKind.MoveUp or InputKind.MoveDown or InputKind.MoveLeft
                or InputKind.MoveRight or InputKind.MoveToDocStart or InputKind.MoveToDocEnd
                or InputKind.MoveToLineStart or InputKind.MoveToLineEnd or InputKind.TypeChar
                or InputKind.SpeakFocus)
                RefreshLines();
            return base.OnInput(input);
        }

        public override bool ReservesKey(KeyCombo combo) =>
            Commands.Reserves(combo) || base.ReservesKey(combo);
    }

    internal sealed partial class NotificationItem : Element
    {
        public PostedNotification Posted { get; }

        public NotificationItem(PostedNotification posted) => Posted = posted;

        [Field] public partial string? Value { get; set; }
    }

    private sealed partial class TaskItem : Element
    {
        public HostedApp Hosted { get; }

        public TaskItem(HostedApp hosted) => Hosted = hosted;

        [Field] public string Value => Hosted.Name;
    }
}
