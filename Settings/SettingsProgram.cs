using Lightspeed.Core;
using Lightspeed.Files;
using Srui;
using Srui.Core;

[assembly: ProgramAssembly(typeof(Lightspeed.Settings.SettingsEntry))]

namespace Lightspeed.Settings;

/// <summary>
/// Settings - one searchable list over every program's declared
/// configuration (see <see cref="Capability.DeclaresSettings"/>), the
/// way an editor's unified settings page works: type to filter across
/// names, descriptions, and keywords, activate to edit. Editors open
/// as dialogs, so Escape always walks back out. Toggles flip in place.
/// The indexing log rides along as a page item - not a setting, but
/// findable the same way.
/// </summary>
public sealed class SettingsEntry : IProgramEntry
{
    /// <inheritdoc/>
    public IEnumerable<ProgramDefinition> Programs(ProgramServices services) =>
        new[]
        {
            SettingsProgram.Create(
                services.Subscriptions, services.IndexLog, services.Programs,
                services.ProgramsRoot, services.Trust, services.Installer, services.Watch),
        };
}

public static partial class SettingsProgram
{
    /// <summary>Settings declares no document of its own: every entry
    /// on its screen edits someone else's - the index's folder list,
    /// the shell's audio and speech settings, other programs'
    /// declarations - which is the whole job. Its own descriptors
    /// cover the shell-owned documents no program declares.</summary>
    public static ProgramDefinition Create(
        IndexSubscriptions subscriptions, IndexLog log, ProgramReport? programs = null,
        string? programsRoot = null, PackageTrust? trust = null,
        ProgramInstaller? installer = null, ProgramWatch? watch = null)
    {
        var report = programs ?? new ProgramReport();
        var root = programsRoot ?? ProgramPackage.DefaultRoot;
        var trusted = trust ?? PackageTrust.Default;
        // The real server, reading the shell's server document on
        // every call; built on first use, since the shell is what
        // carries the document.
        ProgramInstaller Installer(Shell shell) => installer ??= new ProgramInstaller(
            new ProgramFeedClient(ServerSettings.From(shell.Settings)), report, root, trusted,
            ProgramInstaller.DefaultDownloads(root));
        return new()
        {
            Name = "Settings",
            SingleInstance = true,
            Capabilities = new Capability[]
            {
                // What the server publishes, in Home's search; and the
                // pulse that lands a download wherever it was asked for.
                new Capability.ContributesStreamingSearch(shell => new ProgramFeedSearchProvider(
                    Installer(shell).Feed, report,
                    enabled: () => ServerSettings.From(shell.Settings).ApiKey.Length > 0)),
                new Capability.Ticks(shell =>
                {
                    Installer(shell).Pump(shell);
                    watch?.Poll(shell);
                }),
                new Capability.DeclaresSettings(shell => new SettingDescriptor?[]
                {
                    IndexedFolders(subscriptions),
                    BufferSize(shell),
                    SpeechSwitch(shell, "Announce widget type",
                        "Say a widget's role with its name: \"button\", \"list\".",
                        get: s => s.Roles, set: (s, on) => s.Roles = on),
                    SpeechSwitch(shell, "Announce widget shortcut",
                        "Say a widget's key after its name: \"alt h\".",
                        get: s => s.Shortcuts, set: (s, on) => s.Shortcuts = on),
                    SpeechSwitch(shell, "Announce other widget information",
                        "Say a widget's description and whether it has help.",
                        get: s => s.Extras, set: (s, on) => s.Extras = on),
                    TypingEchoChoice(shell),
                    RestoreChoice(shell),
                    SentToSwitch(shell),
                    ProgramDescriptionsSwitch(shell),
                    CloseHidesSwitch(shell),
                    // Folders open in Lightspeed through Windows' registry;
                    // macOS has no such default to hand over.
                    OperatingSystem.IsMacOS() ? null : FileManagerSwitch(),
                    QuickNotificationsSwitch(shell),
                    DoNotDisturbSwitch(shell),
                    SnoozeLength(shell),
                    DriveCache(shell),
                    ApiKey(shell),
                    Server(shell),
                    InstallFolder(shell),
                    EmbeddingModelChoice(shell),
                }.OfType<SettingDescriptor>().ToList()),
            },
            Build = context => Build(
                context,
                new FileDialogs(context.App, subscriptions.Index, context.Shell.Bindings),
                log, report, root, trusted, Installer(context.Shell)),
        };
    }

    /// <summary>How much of a remote drive's fetched files the shell
    /// keeps on disk (the repository CLAUDE.md, section 5.4). The
    /// drives document is the one the registry reads, so a change
    /// applies to the next fetch.</summary>
    private static SettingDescriptor DriveCache(Shell shell) =>
        new SettingDescriptor.WholeNumber(
            "Drive cache size", "Megabytes of remote files kept locally for playback and external programs.",
            Min: 64, Max: 65536,
            Get: () => shell.Settings.Get(DriveSettings.Key, DriveJsonContext.Default.DriveSettings).CacheMb,
            Set: mb =>
            {
                shell.Settings.Get(DriveSettings.Key, DriveJsonContext.Default.DriveSettings).CacheMb = mb;
                return null;
            })
        {
            Keywords = new[] { "drives", "remote", "cache", "rclone" },
        };

    /// <summary>The model programs rank by meaning with, unless one of
    /// their own documents names another (an Organizer system can). A
    /// model not yet on this machine is fetched the first time it is
    /// asked for.</summary>
    private static SettingDescriptor EmbeddingModelChoice(Shell shell) =>
        new SettingDescriptor.Choice(
            "Embedding model",
            "The model programs use to find things by meaning, fetched from Hugging Face the first time it is needed.",
            Options: () => shell.Embeddings.Models.Select(m => m.Name).ToList(),
            Get: () => shell.Embeddings.Models.ToList().FindIndex(m => m.Id == shell.Embeddings.DefaultModel),
            Set: index =>
            {
                var models = shell.Embeddings.Models;
                if (index < 0 || index >= models.Count)
                    return null;
                EmbeddingSettings.From(shell.Settings).Model = models[index].Id;
                return null;
            })
        {
            Keywords = new[] { "embeddings", "meaning", "organizer", "bge", "minilm", "search" },
        };

    /// <summary>The account's key on the server. Blank until the user
    /// pastes it from the site's Account section.</summary>
    private static SettingDescriptor ApiKey(Shell shell) =>
        new SettingDescriptor.Text(
            "API key",
            "Your key from the Account section of rmichie.com; needed to get programs.",
            Get: () => ServerSettings.From(shell.Settings).ApiKey,
            Set: value =>
            {
                ServerSettings.From(shell.Settings).ApiKey = value.Trim();
                return null;
            })
        {
            Keywords = new[] { "account", "server", "rmichie", "CCI", "sign in" },
        };

    /// <summary>Where programs come from. The default is the real
    /// site; a local server for development is the reason it is a
    /// setting at all.</summary>
    private static SettingDescriptor Server(Shell shell) =>
        new SettingDescriptor.Text(
            "Server",
            "The address programs are listed and downloaded from.",
            Get: () => ServerSettings.From(shell.Settings).Url,
            Set: value =>
            {
                var trimmed = value.Trim();
                ServerSettings.From(shell.Settings).Url =
                    trimmed.Length > 0 ? trimmed : ServerSettings.DefaultUrl;
                return null;
            })
        {
            Keywords = new[] { "rmichie", "url", "address", "download" },
        };

    /// <summary>The folder programs install from by themselves
    /// (<see cref="ProgramWatch"/>): a program's build output, so a
    /// publish there is the whole update. Blank is none.</summary>
    private static SettingDescriptor InstallFolder(Shell shell) =>
        new SettingDescriptor.Path(
            "Install programs from",
            "A folder whose programs install and update by themselves, when signed by a key you trust for them. Others there are ignored.",
            Get: () => ServerSettings.From(shell.Settings).InstallFolder,
            Set: value =>
            {
                ServerSettings.From(shell.Settings).InstallFolder = value.Trim();
                return null;
            })
        {
            Keywords = new[] { "develop", "watch", "artifacts", "lsi", "package", "update" },
        };

    /// <summary>The indexed-folder list: what filesystem search
    /// covers. Add queues a walk (its outcome speaks through the
    /// index's announcements); Remove honors coverage - an entry
    /// inside a broader one is list-only either way. Pump reaps
    /// refused adds while the editor is open to see it happen.</summary>
    private static SettingDescriptor IndexedFolders(IndexSubscriptions subscriptions) =>
        new SettingDescriptor.PathList(
            "Indexed folders",
            "The folders filesystem search covers.",
            Get: () => subscriptions.Folders,
            Add: path => subscriptions.Add(path) switch
            {
                SubscriptionChange.Added => (true, $"Added {path}"),
                SubscriptionChange.AlreadyListed => (false, "Already listed"),
                _ => (false, "Not a valid folder path"),
            },
            Remove: path => subscriptions.Remove(path) switch
            {
                SubscriptionChange.Removed => $"Removed {path}",
                _ => $"{path} is not listed",
            },
            Poll: subscriptions.Pump)
        {
            Keywords = new[] { "index", "search", "folders" },
        };

    /// <summary>One of the shared speech reader's verbosity switches:
    /// the shell's speech document is the record, and the host's live
    /// verbosity follows it on every flip, so the next announcement is
    /// already trimmed.</summary>
    private static SettingDescriptor SpeechSwitch(
        Shell shell, string name, string description,
        Func<SpeechSettings, bool> get, Action<SpeechSettings, bool> set) =>
        new SettingDescriptor.Toggle(
            name, description,
            Get: () => get(shell.Speech),
            Set: on =>
            {
                set(shell.Speech, on);
                shell.Speech.Apply(shell.Host.Verbosity);
                return null;
            })
        {
            Keywords = new[] { "speech", "verbosity", "screen reader" },
        };

    /// <summary>Whether the shell says where an opened file went when
    /// a running program took it. Its own keywords, not the speech
    /// switches': it is a shell announcement, not verbosity.</summary>
    /// <summary>The notifications' general options (the repository
    /// CLAUDE.md, section 7.4); each program's own are on the
    /// Notifications page.</summary>
    private static SettingDescriptor QuickNotificationsSwitch(Shell shell) =>
        new SettingDescriptor.Toggle(
            "Quick notifications opens the first notification",
            "The Notifications command opens the newest notification at once, rather than going to the list.",
            Get: () => shell.Notifications.Settings.QuickOpens,
            Set: on =>
            {
                shell.Notifications.Settings.QuickOpens = on;
                return null;
            })
        {
            Keywords = new[] { "notifications", "win alt n" },
        };

    private static SettingDescriptor DoNotDisturbSwitch(Shell shell) =>
        new SettingDescriptor.Toggle(
            "Do not disturb",
            "Notifications still arrive in the list, without a sound or being read.",
            Get: () => shell.Notifications.DoNotDisturb,
            Set: on =>
            {
                shell.Notifications.DoNotDisturb = on;
                return null;
            })
        {
            Keywords = new[] { "notifications", "quiet", "silent" },
        };

    private static SettingDescriptor SnoozeLength(Shell shell) =>
        new SettingDescriptor.WholeNumber(
            "Snooze length", "Minutes a snoozed notification stays away.",
            Min: 1, Max: 240,
            Get: () => shell.Notifications.Settings.SnoozeMinutes,
            Set: minutes =>
            {
                shell.Notifications.Settings.SnoozeMinutes = minutes;
                return null;
            })
        {
            Keywords = new[] { "notifications", "snooze" },
        };

    /// <summary>What closing the window does. Off, it quits; on, the
    /// window hides in the system tray and Lightspeed keeps running,
    /// which is what lets notifications and system-wide keys go on
    /// working with no window open. The shell's tick puts the icon
    /// there, and takes it away, as this flips.</summary>
    private static SettingDescriptor CloseHidesSwitch(Shell shell) =>
        new SettingDescriptor.Toggle(
            OperatingSystem.IsMacOS()
                ? "Closing the window hides Lightspeed in the menu bar"
                : "Alt+F4 hides Lightspeed in the system tray",
            OperatingSystem.IsMacOS()
                ? "Closing the window leaves Lightspeed running, with an icon in the menu bar to open it again. The Quit Lightspeed command quits."
                : "Closing the window leaves Lightspeed running, with an icon in the system tray to open it again. The Quit Lightspeed command quits.",
            Get: () => shell.Window.CloseHides,
            Set: on =>
            {
                shell.Window.CloseHides = on;
                return null;
            })
        {
            Keywords = new[]
            {
                "tray", "notification area", "close", "quit", "exit", "background", "minimize", "window",
            },
        };

    /// <summary>Whether Windows opens folders in Lightspeed
    /// (<see cref="WindowsRegistration.SetFileManager"/>). The
    /// registry is the record, read each time the line is, so it says
    /// what is true whoever changed it. A short description: the
    /// filter matches them loosely.</summary>
    private static SettingDescriptor FileManagerSwitch() =>
        new SettingDescriptor.Toggle(
            "Windows opens folders in Lightspeed",
            "A folder opened anywhere in Windows, a path typed into Run too, comes here.",
            Get: () =>
            {
                try
                {
                    return OperatingSystem.IsWindows()
                        && WindowsRegistration.ForUser() is { IsFileManager: true };
                }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException
                    or System.Security.SecurityException)
                {
                    return false;
                }
            },
            Set: on =>
            {
                if (!OperatingSystem.IsWindows())
                    return "Only on Windows";
                try
                {
                    if (WindowsRegistration.ForUser() is not { } registration)
                        return "Not changed: this is not running as Lightspeed.exe";
                    registration.SetFileManager(on);
                    return null;
                }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException
                    or System.Security.SecurityException)
                {
                    return $"Not changed: {e.Message}";
                }
            })
        {
            Keywords = new[] { "file manager", "default", "replace", "file explorer", "win r" },
        };

    private static SettingDescriptor ProgramDescriptionsSwitch(Shell shell) =>
        new SettingDescriptor.Toggle(
            "Read program descriptions",
            "Say what each program is after its name in Home's programs list. When off, Alt+Space in the list says it.",
            Get: () => shell.Speech.ProgramDescriptions,
            Set: on =>
            {
                shell.Speech.ProgramDescriptions = on;
                return null;
            })
        {
            Keywords = new[] { "home", "tagline", "verbose", "expert" },
        };

    private static SettingDescriptor SentToSwitch(Shell shell) =>
        new SettingDescriptor.Toggle(
            "Announce where opened files go",
            "Say \"Sent to\" and the program when a running one takes an opened file instead of a new one opening.",
            Get: () => shell.Speech.AnnounceSentTo,
            Set: on =>
            {
                shell.Speech.AnnounceSentTo = on;
                return null;
            })
        {
            Keywords = new[] { "sent to", "opened files", "media player", "feed" },
        };

    /// <summary>The echo modes in the order the editor offers them.</summary>
    private static readonly TypingEcho[] EchoModes =
        { TypingEcho.Both, TypingEcho.Characters, TypingEcho.Words, TypingEcho.None };

    /// <summary>What typing echoes - the same document and live
    /// verbosity as the switches, chosen from a fixed set.</summary>
    private static SettingDescriptor TypingEchoChoice(Shell shell) =>
        new SettingDescriptor.Choice(
            "Typing echo",
            "What typing speaks: each character, each completed word, both, or nothing.",
            Options: () => new[] { "Characters and words", "Characters", "Words", "Nothing" },
            Get: () => Math.Max(0, Array.IndexOf(EchoModes, shell.Speech.Echo)),
            Set: index =>
            {
                shell.Speech.Echo = EchoModes[index];
                shell.Speech.Apply(shell.Host.Verbosity);
                return null;
            })
        {
            Keywords = new[] { "speech", "verbosity", "keyboard", "echo", "screen reader" },
        };

    /// <summary>The restore modes in the order the editor offers them.</summary>
    private static readonly RestoreAnnouncement[] RestoreModes =
        { RestoreAnnouncement.Full, RestoreAnnouncement.Changes, RestoreAnnouncement.None };

    /// <summary>What the widget under a closed dialog announces when
    /// focus returns to it - the experience curve: the full
    /// announcement re-anchors a newcomer, the delta serves a user who
    /// trusts silence, nothing serves the expert who knows where they
    /// are. The same document and live verbosity as the
    /// switches.</summary>
    private static SettingDescriptor RestoreChoice(Shell shell) =>
        new SettingDescriptor.Choice(
            "Returning from dialogs",
            "What the widget under a closed dialog says: its full announcement, only what changed, or nothing.",
            Options: () => new[] { "Full announcement", "Changes only", "Nothing" },
            Get: () => Math.Max(0, Array.IndexOf(RestoreModes, shell.Speech.Restore)),
            Set: index =>
            {
                shell.Speech.Restore = RestoreModes[index];
                shell.Speech.Apply(shell.Host.Verbosity);
                return null;
            })
        {
            Keywords = new[] { "speech", "verbosity", "dialog", "restore", "focus", "screen reader" },
        };

    /// <summary>The buffer sizes offered, matching what devices
    /// typically grant.</summary>
    private static readonly uint[] Periods = { 8, 16, 32, 64, 128, 256, 512, 1024 };

    /// <summary>The shared device's buffer size. The audio service
    /// applies it live - the device rebuilds in place with every open
    /// sound surviving - and persists it in the shell's audio
    /// document; Settings only names the offered sizes. Options render
    /// at editor open, because the millisecond labels need the live
    /// sample rate and the listing must not touch the device.</summary>
    private static SettingDescriptor BufferSize(Shell shell) =>
        new SettingDescriptor.Choice(
            "Buffer size",
            "The audio device's period. Smaller answers faster; larger resists dropouts.",
            Options: () =>
            {
                var rate = shell.Audio.SampleRate;
                return Periods
                    .Select(p => $"{p} frames, {p * 1000.0 / rate:0.#} milliseconds")
                    .ToList();
            },
            Get: () =>
            {
                var index = Array.IndexOf(Periods, shell.Audio.PeriodFrames);
                return index >= 0
                    ? index
                    : Array.IndexOf(Periods, AudioSettings.DefaultPeriodFrames);
            },
            Set: index =>
            {
                var requested = Periods[index];
                shell.Audio.PeriodFrames = requested;
                var granted = shell.Audio.GrantedPeriodFrames;
                return granted != requested ? $"Device granted {granted} frames." : null;
            })
        {
            Keywords = new[] { "audio", "latency", "period" },
        };

    /// <summary>One line of the screen: a descriptor, or a plain page
    /// (the log). Value-bearing kinds render their current value in
    /// the line, read live, so the list is the answer to "what is it
    /// set to" without opening anything.</summary>
    private sealed partial class ScreenItem : Element
    {
        private SettingDescriptor? _descriptor;
        private readonly string _name;
        private readonly string _description;
        private IReadOnlyList<string> _keywords;

        /// <summary>Under <see cref="Fuzzy.BonusLimit"/>: a name match
        /// wins only over a description match of the same kind.</summary>
        private const int NameBonus = 1_000;

        public Action Open { get; private set; }

        /// <summary>What a line is the same line as, across a rebuild:
        /// its name and description, which a reloaded program's
        /// setting keeps.</summary>
        public (string Name, string Description) Identity => (_name, _description);

        /// <summary>Take the rebuilt line's descriptor and action,
        /// staying the same item, so the cursor on it neither moves nor
        /// speaks. The old ones are dropped: they are delegates into the
        /// program's old assembly.</summary>
        public ScreenItem Adopt(ScreenItem rebuilt)
        {
            _descriptor = rebuilt._descriptor;
            _keywords = rebuilt._keywords;
            Open = rebuilt.Open;
            return this;
        }

        public ScreenItem(SettingDescriptor descriptor, Action open)
        {
            _descriptor = descriptor;
            _name = descriptor.Name;
            _description = descriptor.Description;
            _keywords = descriptor.Keywords;
            Open = open;
        }

        public ScreenItem(string name, string description, Action open)
        {
            _name = name;
            _description = description;
            _keywords = Array.Empty<string>();
            Open = open;
        }

        [Field]
        public string Value => _descriptor switch
        {
            SettingDescriptor.Toggle t => $"{_name}: {(t.Get() ? "on" : "off")}",
            SettingDescriptor.WholeNumber n => $"{_name}: {n.Get()}",
            SettingDescriptor.Text t when t.Get() is { Length: > 0 } value =>
                $"{_name}: {value}",
            SettingDescriptor.Path p when p.Get() is { Length: > 0 } value =>
                $"{_name}: {value}",
            SettingDescriptor.PathList p => $"{_name}: {p.Get().Count}",
            _ => _name,
        };

        /// <summary>The best of the name, the keywords, and the
        /// description, the name outranking the hidden two among
        /// matches of the same kind - a page and a setting alike.</summary>
        public int? Score(string query)
        {
            int? best = Fuzzy.FuzzyScore(query, _name) is { } named ? named + NameBonus : null;
            foreach (var keyword in _keywords)
                best = Best(best, Fuzzy.FuzzyScore(query, keyword));
            return Best(best, Fuzzy.FuzzyScore(query, _description));
        }

        private static int? Best(int? a, int? b) =>
            a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
    }

    /// <summary>The screen's list: a filter list whose Enter opens the
    /// selection - the same claim <c>SearchList</c> makes, which the
    /// base deliberately does not.</summary>
    private sealed class SettingsList : FilterListBox<ScreenItem>
    {
        // Nameless: the task's name (Settings) carries the identity.
        public SettingsList(IWidgetContainer parent, IReadOnlyList<ScreenItem> items)
            : base(parent, "", items)
        {
            Score = static (item, query) => item.Score(query);
        }

        /// <summary>The bound source changed; read it at the tick end.</summary>
        public void SourceChanged() => Touch();

        protected override bool OnInput(in InputEvent input)
        {
            if (input.Kind == InputKind.Activate && SelectedItem is not null)
            {
                PostActivated();
                return true;
            }
            return base.OnInput(input);
        }
    }

    private static void Build(
        ProgramContext context, FileDialogs dialogs, IndexLog log, ProgramReport programs,
        string programsRoot, PackageTrust trust, ProgramInstaller installer)
    {
        var app = context.App;
        var shell = context.Shell;
        var page = new ProgramFeedPage(app, shell, installer, programs);

        // The descriptors are delegates into their programs, so the
        // screen is rebuilt from the registry whenever it changes -
        // a reloaded program's old descriptors must not be kept.
        List<ScreenItem> Items()
        {
            var items = new List<ScreenItem>();
            foreach (var definition in shell.Definitions)
                foreach (var declared in definition.Capabilities
                    .OfType<Capability.DeclaresSettings>())
                    foreach (var descriptor in declared.Factory(shell))
                        items.Add(new ScreenItem(
                            descriptor, () => Push(app, dialogs, descriptor)));
            items.Add(new ScreenItem(
                "Notifications", "What each program may tell you, with what sound, and how often.",
                () => NotificationsPage.Push(app, shell)));
            items.Add(new ScreenItem(
                "Programs", "What is installed, and what did not load.",
                () => PushPrograms(app, programs)));
            items.Add(new ScreenItem(
                "Trusted keys", "Programs not from CalmComputers that you chose to install.",
                () => PushTrust(app, trust)));
            items.Add(new ScreenItem(
                "Get programs", "Install and update programs from the server.",
                page.Open));
            items.Add(new ScreenItem(
                "Install a program", $"Pick an {ProgramPackage.Extension} package to install.",
                () => dialogs.PushOpenFile(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    path =>
                    {
                        if (path is not null)
                            ProgramInstallDialog.Push(app, path, programsRoot, trust, programs);
                    })));
            // Short descriptions on purpose: the filter matches them
            // loosely, and a long sentence turns up under every query.
            // Adding again is also how a changed set of programs is
            // brought up to date; the outcome line says what it did.
            if (!OperatingSystem.IsMacOS())
                AddWindowsMenuItems(app, shell, items);
            items.Add(new ScreenItem(
                "Indexing log", "What the index did and why.", () => PushLog(app, log)));
            return items;
        }

        static void AddWindowsMenuItems(SruiApp app, Shell shell, List<ScreenItem> items)
        {
            items.Add(new ScreenItem(
                "Add Lightspeed to Windows menus",
                "Put Lightspeed in Open With and the context menu.",
                () => app.Announce(RegisterWithWindows(shell))));
            items.Add(new ScreenItem(
                "Remove Lightspeed from Windows menus",
                "Take Lightspeed out of Open With and the context menu.",
                () => app.Announce(UnregisterFromWindows())));
        }

        // Bound rather than set, because setting a filter list's items
        // resets its cursor; bound, the cursor follows its item. A
        // rebuild keeps every line that is still there as the same
        // item (Adopt), so a program updating while the user is on
        // one of its settings changes nothing they hear.
        var current = Items();
        var list = new SettingsList(app, Array.Empty<ScreenItem>());
        list.BindItems(() => current);
        list.Activated += () => list.SelectedItem?.Open();
        var seenDefinitions = shell.DefinitionsVersion;
        app.StartTicker(200).Tick += () =>
        {
            if (seenDefinitions == shell.DefinitionsVersion)
                return;
            seenDefinitions = shell.DefinitionsVersion;
            var kept = current
                .GroupBy(item => item.Identity)
                .ToDictionary(group => group.Key, group => new Queue<ScreenItem>(group));
            current = Items()
                .Select(rebuilt => kept.TryGetValue(rebuilt.Identity, out var same) && same.Count > 0
                    ? same.Dequeue().Adopt(rebuilt)
                    : rebuilt)
                .ToList();
            list.SourceChanged();
        };
    }

    /// <summary>Put Lightspeed in Windows' Open With and context menus
    /// for what the registered programs open
    /// (<see cref="WindowsRegistration"/>), replacing what an earlier
    /// set of programs left there. Returns what to say.</summary>
    private static string RegisterWithWindows(Shell shell)
    {
        if (!OperatingSystem.IsWindows())
            return "Only on Windows";
        try
        {
            if (WindowsRegistration.ForUser() is not { } registration)
                return "Not registered: this is not running as Lightspeed.exe";
            var (programs, types) = registration.Register(shell.Definitions);
            return $"Registered {Count(programs, "program")} and {Count(types, "file type")}";
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException
            or System.Security.SecurityException)
        {
            return $"Not registered: {e.Message}";
        }
    }

    private static string UnregisterFromWindows()
    {
        if (!OperatingSystem.IsWindows())
            return "Only on Windows";
        try
        {
            if (WindowsRegistration.ForUser() is not { } registration)
                return "Not removed: this is not running as Lightspeed.exe";
            return registration.Unregister() ? "Removed" : "Nothing to remove";
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException
            or System.Security.SecurityException)
        {
            return $"Not removed: {e.Message}";
        }
    }

    private static string Count(int count, string noun) =>
        count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    /// <summary>The Programs page: every program the shell runs, with
    /// its version and where it came from, then every refusal with its
    /// reason - the on-demand reading of the launch dialog (section
    /// 4.5). Read live, so a page opened after a drop is current. A
    /// loaded program says when it was built: the window title's stamp
    /// is the shell's alone, and "is my program change live?" is asked
    /// of a program rebuilt on its own.</summary>
    private static void PushPrograms(SruiApp app, ProgramReport programs)
    {
        var dialog = app.OpenDialog();
        var lines = new List<string>();
        foreach (var record in programs.Programs)
            lines.Add(record.Source == ProgramSource.BuiltIn
                ? $"{record.Name}, built in"
                : BuildStamp.OfProgram(record.Directory) is { } built
                    ? $"{record.Name} {record.Version}, installed, built {BuildStamp.Format(built)}"
                    : $"{record.Name} {record.Version}, installed");
        foreach (var refusal in programs.Refused)
            lines.Add($"Did not load: {refusal}");
        if (lines.Count == 0)
            lines.Add("No programs");
        // Nameless: the user activated "Programs" to get here.
        var list = new ListBox(dialog, "", lines);
        list.Focus();
        dialog.AnnounceOpened();
    }

    /// <summary>The user's trust beyond CalmComputers, one line each: a
    /// key with the programs it may sign, or an unsigned package that
    /// was let in. Remove takes one back; the shell checks trust when
    /// it loads a program, so what it covered stops loading at the
    /// next start - and the line says so, since nothing else would.</summary>
    private static void PushTrust(SruiApp app, PackageTrust trust)
    {
        var dialog = app.OpenDialog();
        var removers = new List<Action>();
        List<string> Lines()
        {
            removers.Clear();
            var lines = new List<string>();
            foreach (var key in trust.Approvals.Keys.ToList())
            {
                var by = key.Publisher.Length > 0 ? $"{key.Publisher}, key" : "Key";
                lines.Add($"{by} {key.KeyId}, for {string.Join(", ", key.Programs)}");
                removers.Add(() => trust.Approvals.Keys.Remove(key));
            }
            foreach (var unsigned in trust.Approvals.Unsigned.ToList())
            {
                lines.Add($"Unsigned {unsigned.Program} {unsigned.Version}");
                removers.Add(() => trust.Approvals.Unsigned.Remove(unsigned));
            }
            if (lines.Count == 0)
                lines.Add("Nothing trusted beyond CalmComputers");
            return lines;
        }
        // Nameless: the user activated "Trusted keys" to get here.
        var list = new ListBox(dialog, "", Lines());
        var remove = new Button(dialog, "Remove");
        remove.Activated += () =>
        {
            if (list.SelectedIndex is var index && (index < 0 || index >= removers.Count))
            {
                app.Announce("Nothing to remove");
                return;
            }
            removers[index]();
            trust.Save();
            list.SetItems(Lines());
            app.Announce("Removed. What it covered stops loading when Lightspeed next starts.");
        };
        list.Focus();
        dialog.AnnounceOpened();
    }

    /// <summary>Route one activated descriptor to its editor. Toggle
    /// is the exception: it flips here, in place, and the line under
    /// the cursor - "Dark mode: on" - is what the user hears, plus any
    /// outcome the setter has to add.</summary>
    private static void Push(SruiApp app, FileDialogs dialogs, SettingDescriptor descriptor)
    {
        switch (descriptor)
        {
            case SettingDescriptor.Toggle toggle:
                if (toggle.Set(!toggle.Get()) is { } outcome)
                    app.Announce(outcome);
                break;
            case SettingDescriptor.Choice choice:
                PushChoice(app, choice);
                break;
            case SettingDescriptor.WholeNumber number:
                PushNumber(app, number);
                break;
            case SettingDescriptor.Text text:
                PushText(app, text);
                break;
            case SettingDescriptor.Path path:
                PushPath(app, dialogs, path);
                break;
            case SettingDescriptor.PathList paths:
                PushPathList(app, dialogs, paths);
                break;
        }
    }

    // The editors' widgets are nameless throughout: the user activated
    // the named line to open them, so the widget holding the value is
    // the whole prompt (CLAUDE.md section 5).
    private static void PushChoice(SruiApp app, SettingDescriptor.Choice choice)
    {
        var dialog = app.OpenDialog();
        var options = choice.Options();
        var box = new ListBox(dialog, "", options);
        var current = choice.Get();
        if (current >= 0 && current < options.Count)
            box.SelectedIndex = current;
        box.Changed += () =>
        {
            if (choice.Set(box.SelectedIndex) is { } outcome)
                app.Announce(outcome);
        };
        box.Focus();
        dialog.AnnounceOpened();
    }

    private static void PushNumber(SruiApp app, SettingDescriptor.WholeNumber number)
    {
        var dialog = app.OpenDialog();
        var slider = new Slider(
            dialog, "", number.Get(), number.Min, number.Max);
        slider.Changed += () =>
        {
            if (number.Set((int)slider.Number) is { } outcome)
                app.Announce(outcome);
        };
        slider.Focus();
        dialog.AnnounceOpened();
    }

    private static void PushText(SruiApp app, SettingDescriptor.Text text)
    {
        var dialog = app.OpenDialog();
        var box = new EditBox(dialog, "") { Text = text.Get() };
        var save = new Button(dialog, "Save");
        save.Activated += () =>
        {
            if (text.Set(box.Text) is { } outcome)
                app.Announce(outcome);
            dialog.Close();
        };
        app.SetPrimary(save);
        box.Focus();
        dialog.AnnounceOpened();
    }

    /// <summary>One folder: the path as typed, Browse into the picker
    /// beside it, Save applies. The same shape as adding to a path
    /// list, minus the list.</summary>
    private static void PushPath(SruiApp app, FileDialogs dialogs, SettingDescriptor.Path path)
    {
        var dialog = app.OpenDialog();
        var box = new EditBox(dialog, "") { Text = path.Get() };
        var browse = new Button(dialog, "Browse");
        var save = new Button(dialog, "Save");

        browse.Activated += () => dialogs.PushPickFolder(
            StartDirectory(box.Text),
            chosen =>
            {
                if (chosen is not null)
                    box.Text = chosen;
            });
        save.Activated += () =>
        {
            if (path.Set(box.Text.Trim()) is { } outcome)
                app.Announce(outcome);
            dialog.Close();
        };

        app.SetPrimary(save);
        box.Focus();
        dialog.AnnounceOpened();
    }

    private static void PushPathList(
        SruiApp app, FileDialogs dialogs, SettingDescriptor.PathList paths)
    {
        var dialog = app.OpenDialog();
        var list = new ListBox(dialog, "", paths.Get());
        var add = new Button(dialog, "Add folder");
        var remove = new Button(dialog, "Remove folder");

        var shown = paths.Get();
        void Refresh()
        {
            var current = paths.Get();
            if (!current.SequenceEqual(shown))
            {
                shown = current;
                list.SetItems(current);
            }
        }
        // The ticker drives background settling (a refused add
        // un-listing itself); the verbs refresh directly.
        var ticker = app.StartTicker(200);
        ticker.Tick += () =>
        {
            paths.Poll?.Invoke();
            Refresh();
        };
        dialog.Closed += ticker.Stop;

        add.Activated += () => PushAddPath(app, dialogs, paths, Refresh);
        remove.Activated += () =>
        {
            if (list.SelectedItem is not { } selected)
            {
                app.Announce("Nothing to remove");
                return;
            }
            app.Announce(paths.Remove(selected.Value ?? ""));
            Refresh();
        };

        list.Focus();
        dialog.AnnounceOpened();
    }

    private static void PushAddPath(
        SruiApp app, FileDialogs dialogs, SettingDescriptor.PathList paths, Action refresh)
    {
        var dialog = app.OpenDialog();
        var path = new EditBox(dialog, "");
        var browse = new Button(dialog, "Browse");
        var ok = new Button(dialog, "Add");

        browse.Activated += () => dialogs.PushPickFolder(
            StartDirectory(path.Text),
            chosen =>
            {
                if (chosen is not null)
                    path.Text = chosen;
            });

        ok.Activated += () =>
        {
            var (accepted, message) = paths.Add(path.Text);
            if (accepted)
                refresh();
            app.Announce(message);
            if (accepted)
                dialog.Close();
        };

        app.SetPrimary(ok);
        path.Focus();
        dialog.AnnounceOpened();
    }

    private static string StartDirectory(string typed) =>
        FileDialogs.StartFolder(typed, FileDialogs.Documents);

    /// <summary>The indexing log, newest first - a read-only snapshot
    /// of the log file at open.</summary>
    private static void PushLog(SruiApp app, IndexLog log)
    {
        var dialog = app.OpenDialog();
        var lines = log.Read();
        var list = new ListBox(
            dialog, "",
            lines.Count > 0 ? lines : new[] { "The log is empty" });
        list.Focus();
        dialog.AnnounceOpened();
    }
}
