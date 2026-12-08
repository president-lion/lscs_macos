using Lightspeed.Core;
using Srui;

namespace Lightspeed.Files;

/// <summary>One line of a directory listing. Marked state rides the
/// entry and is read live through its line. An entry is the same
/// object across reloads of the same directory for as long as the
/// index keeps the node's identity - across a rename or move it saw -
/// so the cursor and marks stay on it while its name and figures are
/// brought up to date.</summary>
public sealed partial class FileEntry : Element
{
    public FileEntry(string name, bool isDirectory, long id)
    {
        Name = name;
        IsDirectory = isDirectory;
        Id = id;
    }

    public string Name { get; internal set; }
    public bool IsDirectory { get; }
    public bool Marked { get; internal set; }

    /// <summary>The index's node identity, 0 for a remote entry.</summary>
    public long Id { get; }

    /// <summary>Size and modification time as the listing carried them
    /// - the index's figures for a local entry, the drive's for a
    /// remote one; null means stat on demand, which only a listing
    /// from before the index knew the entry leaves.</summary>
    public long? Size { get; internal set; }
    public DateTime? Modified { get; internal set; }

    // Folders read as their bare name - no role suffix; the browsing
    // context carries it.
    [Field] public string Value => Name + (Marked ? ", marked" : "");
}

/// <summary>What <see cref="DirectoryPane"/> does with Enter on a
/// folder. See <see cref="DirectoryPane.EnterOnFolder"/>.</summary>
public enum FolderActivation
{
    /// <summary>Raise <see cref="DirectoryPane.FolderActivated"/>.</summary>
    Deliver,
    /// <summary>Enter the folder, as Right does.</summary>
    Descend,
}

public enum SortKey
{
    Name,
    Type,
    Size,
    Date,
}

/// <summary>
/// The directory pane: a list over one directory with the shared file
/// vocabulary - descend/ascend navigation, marks, the file clipboard,
/// delete/rename/new-folder, sorting, refresh. Listings come from the
/// index, which pulls in any directory it does not know the moment
/// browsing asks; every mutation writes through to the index so
/// search never lags an operation the user just made. Activating a file (or requesting Open
/// With) is the host's business, delivered through drain-time events.
/// Its widget-owned commands (<see cref="Commands"/>) are the pane's
/// contribution to the palette, under the shared "Files" identity so
/// rebinds follow the widget into every host.
/// </summary>
public class DirectoryPane : ListBox<FileEntry>, ICommandOwner
{
    private readonly FileIndexService _index;
    private SortKey _sortKey = SortKey.Name;
    private bool _sortDescending;
    // The index's stamp for the directory as last listed, and the
    // ticker that compares it while the pane has focus.
    private long _listedVersion;
    private Ticker? _watch;

    /// <summary>How often a focused pane asks the index whether its
    /// listing is stale. The question is a dictionary lookup.</summary>
    public const uint WatchIntervalMs = 500;

    public string CurrentDirectory { get; private set; }
    public FileClipboard Clipboard { get; set; } = FileClipboard.Shared;

    /// <summary>Recycle-bin strategy; tests substitute so suites never
    /// touch the real bin.</summary>
    public Func<IReadOnlyList<string>, bool> RecycleDelete { get; set; } =
        ShellFileOps.MoveToRecycleBin;

    /// <summary>Enter on a file (drain time). The path is absolute.</summary>
    public event Action<string>? FileActivated;

    /// <summary>Enter on a folder while <see cref="EnterOnFolder"/> is
    /// Deliver (drain time). The path is absolute.</summary>
    public event Action<string>? FolderActivated;

    /// <summary>What Enter on a folder does. Deliver, the default,
    /// raises <see cref="FolderActivated"/>: the folder is the answer,
    /// as a file is to <see cref="FileActivated"/>. Descend enters it,
    /// which a host where a folder can never be the answer - Explorer,
    /// the open and save dialogs - opts into. Right always descends
    /// and Left always ascends, whichever is set.</summary>
    public FolderActivation EnterOnFolder { get; set; } = FolderActivation.Deliver;

    /// <summary>Enter on a macOS application bundle (a folder named
    /// .app) is a file's Enter: the Finder runs one rather than opening
    /// it, and so does a host that turns this on. Right still enters
    /// it, which is the Finder's Show Package Contents.</summary>
    public bool BundlesAreFiles { get; set; }

    /// <summary>Keep the pane on local drives: the drive picker lists
    /// no remotes and offers no drive management. For a host whose
    /// answer goes to ordinary file APIs, where a remote path names
    /// nothing.</summary>
    public bool LocalOnly { get; set; }

    /// <summary>Shift+Enter anywhere (drain time).</summary>
    public event Action<string>? OpenWithRequested;

    /// <summary>The pane moved to another directory (drain time).</summary>
    public event Action<string>? DirectoryChanged;

    public CommandSet Commands { get; }

    /// <summary>Commands the pane's Find (Ctrl+F) takes too while it is
    /// open, beside its own keys: for a caller that follows Find's cursor
    /// (<see cref="FindCursorMoved"/>) as it follows the pane's - a synth
    /// previewing the preset under either, with the same keys for how
    /// loud. In the pane's namespace, so a rebinding holds in both.</summary>
    public CommandSet FindCommands { get; }

    /// <summary>Whether the pane's Find is open.</summary>
    public bool Finding { get; private set; }

    /// <summary>The path under the cursor in the pane's Find, each time
    /// it becomes another: null with no result under it, as when Find
    /// opens, and once more when Find closes, <see cref="Finding"/> then
    /// false and the cursor that counts the pane's again.</summary>
    public event Action<string?>? FindCursorMoved;

    internal void FindMoved(bool open, string? path)
    {
        Finding = open;
        FindCursorMoved?.Invoke(path);
    }

    public DirectoryPane(IWidgetContainer parent, FileIndexService index, string directory,
        CommandBindings? bindings = null)
        : base(parent, DisplayName(directory), Array.Empty<FileEntry>(), numbered: true)
    {
        // One namespace for every pane, wherever it is hosted: a
        // rebound Rename follows the widget from Explorer into any
        // app's file dialogs.
        Commands = new CommandSet(bindings, "Files");
        FindCommands = new CommandSet(bindings, "Files");
        _index = index;
        CurrentDirectory = Drives.Normalize(directory);
        BuildCommands();
        Reload(rememberName: null);
    }

    public string FullPathOf(FileEntry entry) => Drives.Combine(CurrentDirectory, entry.Name);

    internal FileIndexService Index => _index;

    /// <summary>The drive registry, through the index.</summary>
    public Drives Drives => _index.Drives;

    /// <summary>The marked paths, or the selected entry when nothing
    /// is marked - the operand of every multi-file verb.</summary>
    public IReadOnlyList<string> MarkedPaths()
    {
        var marked = Items.Where(e => e.Marked).Select(FullPathOf).ToList();
        if (marked.Count == 0 && SelectedItem is { } selected)
            marked.Add(FullPathOf(selected));
        return marked;
    }

    // -- Input --

    protected override bool OnInput(in InputEvent input)
    {
        switch (input.Kind)
        {
            case InputKind.Activate when SelectedItem is { } entry:
                var activated = FullPathOf(entry);
                if (!entry.IsDirectory
                    || (BundlesAreFiles && Executables.IsAppBundle(activated, isDirectory: true)))
                    Post(() => FileActivated?.Invoke(activated));
                else if (EnterOnFolder == FolderActivation.Descend)
                    Descend(entry);
                else
                    Post(() => FolderActivated?.Invoke(activated));
                return true;
            case InputKind.SecondaryActivate when SelectedItem is { } entry:
                var target = FullPathOf(entry);
                Post(() => OpenWithRequested?.Invoke(target));
                return true;
            case InputKind.MoveRight when SelectedItem is { IsDirectory: true } entry:
                Descend(entry);
                return true;
            case InputKind.MoveLeft:
            case InputKind.DeleteBackward:
                Ascend();
                return true;
        }
        if (Commands.TryHandle(input))
            return true;
        return base.OnInput(input);
    }

    public override bool ReservesKey(KeyCombo combo)
    {
        if (!combo.Ctrl && !combo.Alt && !combo.Shift
            && (combo.Key == Key.Enter || combo.Key == Key.Left
                || combo.Key == Key.Right || combo.Key == Key.Backspace))
            return true;
        if (combo == KeyCombo.WithShift(Key.Enter))
            return true;
        return Commands.Reserves(combo) || base.ReservesKey(combo);
    }

    // -- Following the disk --
    // The index stamps every directory it knows (DirectoryVersion);
    // the pane keeps the stamp it listed under and reloads when they
    // differ. Nothing holds the pane: it asks on every focus arrival
    // and, while focused, from a ticker that stops itself once focus
    // has gone elsewhere. The pane's own operations reload and record
    // the stamp afterwards, so they never trigger a second reload.

    protected override void OnFocusGained()
    {
        base.OnFocusGained();
        // A crumb has no watcher; one stat on arrival catches what
        // changed while the user was away.
        // A crumb has no watcher; one stat on arrival catches what
        // changed while the user was away and moves the stamp if
        // anything did. The ticker asks only about the stamp.
        _index.RevalidateCrumb(CurrentDirectory);
        FollowDisk();
        if (_watch is not null)
            return;
        _watch = App.StartTicker(WatchIntervalMs);
        _watch.Tick += () =>
        {
            if (!IsFocused)
            {
                _watch?.Stop();
                _watch = null;
                return;
            }
            FollowDisk();
        };
    }

    /// <summary>Reload when the index knows the listing has changed.
    /// Silent while the entry under the cursor survives - the count
    /// and position moving around the user is not news they need read
    /// - and the arrow-move reading of the survivor when it is gone.
    /// A prefix being typed is kept.</summary>
    private void FollowDisk()
    {
        if (_index.DirectoryVersion(CurrentDirectory) == _listedVersion)
            return;
        var was = SelectedItem;
        if (!Reload(rememberName: was?.Name, keepTypeahead: true, rememberId: was?.Id ?? 0))
            return;
        if (ReferenceEquals(SelectedItem, was))
            Suppress(Fields.Count, Fields.Position);
        else
            PostChanged();
    }

    // -- Navigation --

    private void Descend(FileEntry entry)
    {
        var destination = FullPathOf(entry);
        var previous = CurrentDirectory;
        CurrentDirectory = destination;
        if (!Reload(rememberName: null))
        {
            // Reload spoke the refusal and replaced nothing, so the
            // pane still shows where it was; only the directory needs
            // putting back.
            CurrentDirectory = previous;
            return;
        }
        Post(() => DirectoryChanged?.Invoke(destination));
        // The user just chose the folder - the tick end reads what's
        // in it, not its name.
        Suppress(Fields.Name);
    }

    private void Ascend()
    {
        var parent = Drives.Parent(CurrentDirectory);
        if (parent is null)
        {
            Announce("Top of drive");
            return;
        }
        var cameFrom = Path.GetFileName(CurrentDirectory);
        var previous = CurrentDirectory;
        CurrentDirectory = parent;
        if (!Reload(rememberName: cameFrom))
        {
            CurrentDirectory = previous;
            return;
        }
        Post(() => DirectoryChanged?.Invoke(parent));
        // Ascending needs orientation: the pane's new name (the folder
        // we landed in) and the selection (the folder we came out of)
        // are both what changed, and the tick end reads them.
    }

    /// <summary>Jump to a path's directory and select its entry - the
    /// reveal used by search picks and save-dialog prefills. The caller
    /// speaks.</summary>
    public bool RevealPath(string path)
    {
        var parent = Drives.Parent(path);
        if (parent is null)
            return false;
        var previous = CurrentDirectory;
        CurrentDirectory = parent;
        if (!Reload(rememberName: Path.GetFileName(Path.TrimEndingDirectorySeparator(path))))
        {
            CurrentDirectory = previous;
            Reload(rememberName: null);
            return false;
        }
        if (!string.Equals(previous, parent, StringComparison.OrdinalIgnoreCase))
            Post(() => DirectoryChanged?.Invoke(parent));
        Suppress(Fields.Name);
        // The selection moved even when the directory did not.
        PostChanged();
        return true;
    }

    /// <summary>Jump straight into a directory - a drive root, a
    /// breadcrumb. Silent like <see cref="RevealPath"/>: the caller
    /// (or its closing focus restore) speaks. An unreadable target
    /// announces itself and leaves the pane where it was.</summary>
    public bool NavigateTo(string directory)
    {
        var previous = CurrentDirectory;
        CurrentDirectory = Drives.Normalize(directory);
        if (!Reload(rememberName: null))
        {
            CurrentDirectory = previous;
            Reload(rememberName: null);
            return false;
        }
        if (!string.Equals(previous, CurrentDirectory, StringComparison.OrdinalIgnoreCase))
        {
            var landed = CurrentDirectory;
            Post(() => DirectoryChanged?.Invoke(landed));
        }
        Suppress(Fields.Name);
        return true;
    }

    // -- Marks --

    // The mark verbs speak for themselves; the entry's line changing
    // under the cursor is the same fact, so it stays out of the tick.

    public void ToggleMark()
    {
        if (SelectedItem is not { } entry)
            return;
        entry.Marked = !entry.Marked;
        Suppress(Fields.Value);
        Announce(entry.Marked ? "Marked" : "Unmarked");
        PostChanged();
    }

    public void MarkRange()
    {
        // Ports the Rust mark_range: the two existing marks are the
        // anchors, and every entry between them (inclusive) is marked.
        var marked = new List<int>();
        for (var i = 0; i < Items.Count; i++)
            if (Items[i].Marked)
                marked.Add(i);
        if (marked.Count != 2)
        {
            Announce("Mark range needs 2 marks");
            return;
        }
        var lo = marked[0];
        var hi = marked[1];
        for (var i = lo; i <= hi; i++)
            Items[i].Marked = true;
        Suppress(Fields.Value);
        Announce($"Marked {hi - lo + 1}");
        PostChanged();
    }

    public void MarkAll()
    {
        foreach (var entry in Items)
            entry.Marked = true;
        Suppress(Fields.Value);
        Announce($"Marked {Items.Count}");
        PostChanged();
    }

    public void ClearMarks()
    {
        var had = Items.Count(e => e.Marked);
        foreach (var entry in Items)
            entry.Marked = false;
        Suppress(Fields.Value);
        Announce(had == 0 ? "No marks" : "Marks cleared");
        PostChanged();
    }

    // -- File operations --

    public void CopySelection()
    {
        var paths = MarkedPaths();
        if (paths.Count == 0)
        {
            Announce("Nothing to copy");
            return;
        }
        Clipboard.SetCopy(paths);
        Announce(paths.Count == 1
            ? $"Copied {Path.GetFileName(paths[0])}"
            : $"Copied {paths.Count} items");
    }

    public void CutSelection()
    {
        var paths = MarkedPaths();
        if (paths.Count == 0)
        {
            Announce("Nothing to cut");
            return;
        }
        Clipboard.SetCut(paths);
        Announce(paths.Count == 1
            ? $"Cut {Path.GetFileName(paths[0])}"
            : $"Cut {paths.Count} items");
    }

    public void Paste()
    {
        if (Clipboard.IsEmpty)
        {
            Announce("Clipboard is empty");
            return;
        }
        var moved = Clipboard.Cut;
        var sources = Clipboard.Paths.ToList();
        var transfers = Drives.For(App);
        // One summary line for the batch, not a dialog per failure.
        transfers.AnnounceFailures = false;
        int done = 0, skipped = 0, failed = 0;
        string? lastName = null;
        var cancelled = false;

        void Finish()
        {
            if (moved)
                Clipboard.Clear();
            Reload(rememberName: lastName ?? SelectedItem?.Name);
            var verb = moved ? "Moved" : "Pasted";
            var summary = $"{verb} {done}";
            if (skipped > 0)
                summary += $", {skipped} already here";
            if (failed > 0)
                summary += $", {failed} failed";
            if (cancelled)
                summary += ", cancelled";
            Announce(summary);
            PostChanged();
        }

        // Each transfer delivers on a later drain, so the batch is a
        // chain: one item, then the next from its callback.
        void Next(int i)
        {
            if (i == sources.Count || cancelled)
            {
                Finish();
                return;
            }
            var source = sources[i];
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
            var destination = Drives.Combine(CurrentDirectory, name);
            bool isDirectory;
            try
            {
                if (Drives.Exists(destination))
                {
                    skipped++;
                    Next(i + 1);
                    return;
                }
                isDirectory = Drives.IsDirectory(source);
            }
            catch (DriveException)
            {
                failed++;
                Next(i + 1);
                return;
            }
            void Done(Outcome<string> outcome)
            {
                if (outcome.Completed)
                {
                    if (moved)
                        _index.ApplyRename(source, destination);
                    else
                        _index.ApplyCreate(destination, isDirectory);
                    done++;
                    lastName = name;
                }
                else if (outcome.Cancelled)
                    cancelled = true;
                else
                    failed++;
                Next(i + 1);
            }
            if (moved)
                transfers.Move(source, destination, Done);
            else
                transfers.Copy(source, destination, Done);
        }

        Next(0);
    }

    /// <summary>Deletes the marked paths - recycle bin by default,
    /// permanent on request. The confirm dialog is the caller
    /// (<see cref="FileDialogs"/>); this is the committed act.</summary>
    public void DeleteMarked(bool permanent)
    {
        var paths = MarkedPaths();
        if (paths.Count == 0)
        {
            Announce("Nothing to delete");
            return;
        }
        var survivor = SurvivorName(paths);
        // A remote drive has no recycle bin: its deletes are final.
        if (permanent || !Drives.IsLocal(CurrentDirectory))
        {
            int done = 0, failed = 0;
            foreach (var path in paths)
            {
                try
                {
                    Drives.Delete(path);
                    _index.ApplyRemove(path);
                    done++;
                }
                catch (DriveException)
                {
                    failed++;
                }
            }
            Reload(rememberName: survivor);
            Announce(failed == 0 ? $"Deleted {done}" : $"Deleted {done}, {failed} failed");
        }
        else
        {
            if (RecycleDelete(paths))
            {
                foreach (var path in paths)
                    _index.ApplyRemove(path);
                Reload(rememberName: survivor);
                Announce(paths.Count == 1
                    ? $"{Path.GetFileName(paths[0])} moved to the recycle bin"
                    : $"{paths.Count} items moved to the recycle bin");
            }
            else
            {
                Announce("The recycle bin refused; nothing was deleted");
            }
        }
        PostChanged();
    }

    /// <summary>Where the selection lands after a delete: the first
    /// surviving entry past the selection, else the nearest one before
    /// it - the file-manager convention, so a delete never throws the
    /// user back to the top of the listing.</summary>
    private string? SurvivorName(IReadOnlyList<string> doomed)
    {
        var set = new HashSet<string>(doomed, StringComparer.OrdinalIgnoreCase);
        var items = Items;
        var from = Math.Max(SelectedIndex, 0);
        for (var i = from; i < items.Count; i++)
            if (!set.Contains(FullPathOf(items[i])))
                return items[i].Name;
        for (var i = Math.Min(from, items.Count) - 1; i >= 0; i--)
            if (!set.Contains(FullPathOf(items[i])))
                return items[i].Name;
        return null;
    }

    public bool TryRename(string newName, out string error)
    {
        error = "";
        if (SelectedItem is not { } entry)
        {
            error = "Nothing selected";
            return false;
        }
        newName = newName.Trim();
        if (newName.Length == 0)
        {
            error = "The name is empty";
            return false;
        }
        if (string.Equals(newName, entry.Name, StringComparison.Ordinal))
        {
            error = "The name is unchanged";
            return false;
        }
        var source = FullPathOf(entry);
        var destination = Drives.Combine(CurrentDirectory, newName);
        try
        {
            if (Drives.Exists(destination))
            {
                error = $"{newName} already exists";
                return false;
            }
            Drives.Rename(source, destination);
        }
        catch (DriveException e)
        {
            error = e.Message;
            return false;
        }
        _index.ApplyRename(source, destination);
        Reload(rememberName: newName);
        Announce($"Renamed to {newName}");
        PostChanged();
        return true;
    }

    public bool TryCreateFolder(string name, out string error)
    {
        error = "";
        name = name.Trim();
        if (name.Length == 0)
        {
            error = "The name is empty";
            return false;
        }
        var destination = Drives.Combine(CurrentDirectory, name);
        try
        {
            if (Drives.Exists(destination))
            {
                error = $"{name} already exists";
                return false;
            }
            Drives.CreateDirectory(destination);
        }
        catch (DriveException e)
        {
            error = e.Message;
            return false;
        }
        _index.ApplyCreate(destination, isDirectory: true);
        Reload(rememberName: name);
        Announce($"Created {name}");
        PostChanged();
        return true;
    }

    public void RefreshListing()
    {
        // Cached shallow entries have no watcher; refresh is their
        // way back in line with the disk.
        _index.Refresh(CurrentDirectory);
        Reload(rememberName: SelectedItem?.Name, rememberId: SelectedItem?.Id ?? 0);
        // The listing is rebuilt but the user is where they were.
        Suppress(Fields.Value, Fields.Position, Fields.Count);
        Announce("Refreshed");
        PostChanged();
    }

    /// <summary>Sort by a key; the same key again flips direction.</summary>
    public void SortBy(SortKey key)
    {
        if (_sortKey == key)
            _sortDescending = !_sortDescending;
        else
        {
            _sortKey = key;
            _sortDescending = false;
        }
        Reload(rememberName: SelectedItem?.Name, rememberId: SelectedItem?.Id ?? 0);
        // The same entry: the sort is the news, not where it left it.
        Suppress(Fields.Value, Fields.Position);
        Announce($"Sorted by {_sortKey.ToString().ToLowerInvariant()}"
            + (_sortDescending ? ", descending" : ""));
        PostChanged();
    }

    // -- Loading and sorting --

    /// <summary>List the directory afresh. The cursor lands on the
    /// entry whose identity is <paramref name="rememberId"/> - the
    /// same entry whatever it is now called - else on
    /// <paramref name="rememberName"/>, else at its old place clamped,
    /// the nearest survivor as a list's own removal lands, or at the
    /// top when nothing was asked for. A reload the user did not ask
    /// for keeps the prefix they are typing
    /// (<paramref name="keepTypeahead"/>).</summary>
    private bool Reload(string? rememberName, bool keepTypeahead = false, long rememberId = 0)
    {
        // A crumb is checked against the disk once whenever it is
        // listed; under a full root this returns at once.
        _index.RevalidateCrumb(CurrentDirectory);
        var entries = ListEntries();
        if (entries is null)
        {
            Announce($"Cannot read {DisplayName(CurrentDirectory)}");
            return false;
        }
        // Recorded after the listing, which may itself have filled a
        // crumb and moved the stamp.
        _listedVersion = _index.DirectoryVersion(CurrentDirectory);
        // A new listing invalidates any half-typed prefix: entering a
        // folder and typing right away must start a fresh search, not
        // wait out the typeahead timeout.
        if (!keepTypeahead)
            ResetTypeahead();
        // The pane is named for the folder it shows; the tick end reads
        // the name when it changed, unless the navigation flow keeps it
        // out (Descend: the user just chose the folder).
        Name = DisplayName(CurrentDirectory);
        SortEntries(entries);
        var found = rememberId != 0 ? entries.FindIndex(e => e.Id == rememberId) : -1;
        if (found < 0 && rememberName is not null)
            found = entries.FindIndex(e =>
                string.Equals(e.Name, rememberName, StringComparison.OrdinalIgnoreCase));
        var landing = rememberName is null && rememberId == 0
            ? 0
            : found >= 0
                ? found
                : Math.Clamp(SelectedIndex, 0, Math.Max(0, entries.Count - 1));
        Items = entries;
        SelectedIndex = landing;
        return true;
    }

    // The entries of the directory last listed, by the index's node
    // identity - by name for a remote listing, which has none: a
    // reload of the same directory hands back the same objects, so
    // the cursor keeps its entry (and a refresh, a sort, a paste that
    // pasted nothing read as nothing new), marks survive a refresh,
    // and an entry renamed from outside is still the entry, under its
    // new name. A different directory starts afresh.
    private string? _listedDirectory;
    private Dictionary<long, FileEntry> _listedById = new();
    private Dictionary<string, FileEntry> _listedByName = new(StringComparer.OrdinalIgnoreCase);

    private List<FileEntry>? ListEntries()
    {
        // The index answers everything: known directories from its
        // forest, anything else through its own synchronous shallow
        // fill. Null means genuinely unreadable.
        var hits = _index.ListChildren(CurrentDirectory);
        if (hits is null)
            return null;
        var same = string.Equals(_listedDirectory, CurrentDirectory, StringComparison.OrdinalIgnoreCase);
        var byId = new Dictionary<long, FileEntry>();
        var byName = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<FileEntry>();
        foreach (var hit in hits)
        {
            FileEntry? entry = null;
            if (same)
            {
                if (hit.Id != 0)
                    _listedById.TryGetValue(hit.Id, out entry);
                else
                    _listedByName.TryGetValue(hit.Name, out entry);
                if (entry is not null && entry.IsDirectory != hit.IsDirectory)
                    entry = null;
            }
            entry ??= new FileEntry(hit.Name, hit.IsDirectory, hit.Id);
            entry.Name = hit.Name;
            entry.Size = hit.Size;
            entry.Modified = hit.Modified;
            if (hit.Id != 0)
                byId[hit.Id] = entry;
            else
                byName[hit.Name] = entry;
            entries.Add(entry);
        }
        _listedDirectory = CurrentDirectory;
        _listedById = byId;
        _listedByName = byName;
        return entries;
    }

    private void SortEntries(List<FileEntry> entries)
    {
        Comparison<FileEntry> byKey = _sortKey switch
        {
            SortKey.Type => (a, b) => string.CompareOrdinal(
                Path.GetExtension(a.Name).ToLowerInvariant(),
                Path.GetExtension(b.Name).ToLowerInvariant()),
            SortKey.Size => (a, b) =>
                (a.IsDirectory ? 0L : SizeOf(a)).CompareTo(b.IsDirectory ? 0L : SizeOf(b)),
            SortKey.Date => (a, b) => DateOf(a).CompareTo(DateOf(b)),
            _ => (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
        };
        entries.Sort((a, b) =>
        {
            // Folders always first, whatever the key or direction.
            if (a.IsDirectory != b.IsDirectory)
                return a.IsDirectory ? -1 : 1;
            var result = byKey(a, b);
            if (result != 0)
                return _sortDescending ? -result : result;
            // Equal keys keep stable name order in either direction.
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
    }

    // The listing's own figures, which it now always carries; the stat
    // is the fallback for an entry that arrived without them. Never
    // the gate: a remote listing always carries them.

    private long SizeOf(FileEntry entry)
    {
        if (entry.Size is { } size)
            return size;
        try
        {
            return new FileInfo(FullPathOf(entry)).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private long DateOf(FileEntry entry)
    {
        if (entry.Modified is { } modified)
            return modified.Ticks;
        try
        {
            return File.GetLastWriteTimeUtc(FullPathOf(entry)).Ticks;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    internal static string DisplayName(string path) => Drives.DisplayName(path);

    // -- Commands --

    private void BuildCommands()
    {
        Commands.Add(new Command
        {
            Name = "Mark",
            Category = "Selection",
            Description = "Mark or unmark the selected entry",
            Binding = SystemCombos.Mark(App.KeyboardConvention),
            Execute = ToggleMark,
        });
        Commands.Add(new Command
        {
            Name = "Mark Range",
            Category = "Selection",
            Description = "Mark from one mark to the other",
            Binding = KeyCombo.CtrlShift(Key.Space),
            Execute = MarkRange,
        });
        Commands.Add(new Command
        {
            Name = "Mark All",
            Category = "Selection",
            Binding = KeyCombo.WithCtrl(Key.Char('a')),
            Execute = MarkAll,
        });
        Commands.Add(new Command
        {
            Name = "Clear Marks",
            Category = "Selection",
            Binding = KeyCombo.CtrlShift(Key.Char('a')),
            Execute = ClearMarks,
        });
        Commands.Add(new Command
        {
            Name = "Copy",
            Category = "File",
            Binding = KeyCombo.WithCtrl(Key.Char('c')),
            Execute = CopySelection,
        });
        Commands.Add(new Command
        {
            Name = "Cut",
            Category = "File",
            Binding = KeyCombo.WithCtrl(Key.Char('x')),
            Execute = CutSelection,
        });
        Commands.Add(new Command
        {
            Name = "Paste",
            Category = "File",
            Binding = KeyCombo.WithCtrl(Key.Char('v')),
            Execute = Paste,
            Enabled = () => !Clipboard.IsEmpty,
        });
        Commands.Add(new Command
        {
            Name = "Delete",
            Category = "File",
            Description = "Move to the recycle bin",
            Binding = KeyCombo.Plain(Key.Delete),
            Execute = () => FileDialogs.PushDeleteConfirm(this, permanent: false),
        });
        Commands.Add(new Command
        {
            Name = "Delete Permanently",
            Category = "File",
            Binding = KeyCombo.WithShift(Key.Delete),
            Execute = () => FileDialogs.PushDeleteConfirm(this, permanent: true),
        });
        Commands.Add(new Command
        {
            Name = "Rename",
            Category = "File",
            Binding = KeyCombo.Plain(Key.F(2)),
            Execute = () => FileDialogs.PushRename(this),
            Enabled = () => SelectedItem is not null,
        });
        Commands.Add(new Command
        {
            Name = "New Folder",
            Category = "File",
            Binding = KeyCombo.CtrlShift(Key.Char('n')),
            Execute = () => FileDialogs.PushNewFolder(this),
        });
        Commands.Add(new Command
        {
            Name = "Properties",
            Category = "File",
            Description = "Name, size, dates and type of the selected entry",
            Binding = KeyCombo.WithAlt(Key.Enter),
            Execute = () => FileDialogs.PushProperties(this),
            Enabled = () => SelectedItem is not null,
        });
        Commands.Add(new Command
        {
            Name = "Find",
            Category = "Edit",
            Description = "Search this folder and everything under it",
            Binding = KeyCombo.WithCtrl(Key.Char('f')),
            Execute = () => FileDialogs.PushFindInFolder(this),
        });
        Commands.Add(new Command
        {
            Name = "Go to Drive",
            Category = "Navigation",
            Description = "Jump to another drive's root",
            Binding = KeyCombo.WithCtrl(Key.Char('d')),
            Execute = () => FileDialogs.PushGoToDrive(this),
        });
        Commands.Add(new Command
        {
            Name = "Refresh",
            Category = "Navigation",
            Binding = KeyCombo.Plain(Key.F(5)),
            Execute = RefreshListing,
        });
        Commands.Add(new Command
        {
            Name = "Sort by Name",
            Category = "Sort",
            Binding = KeyCombo.CtrlShift(Key.Char('1')),
            Execute = () => SortBy(SortKey.Name),
        });
        Commands.Add(new Command
        {
            Name = "Sort by Type",
            Category = "Sort",
            Binding = KeyCombo.CtrlShift(Key.Char('2')),
            Execute = () => SortBy(SortKey.Type),
        });
        Commands.Add(new Command
        {
            Name = "Sort by Size",
            Category = "Sort",
            Binding = KeyCombo.CtrlShift(Key.Char('3')),
            Execute = () => SortBy(SortKey.Size),
        });
        Commands.Add(new Command
        {
            Name = "Sort by Date",
            Category = "Sort",
            Binding = KeyCombo.CtrlShift(Key.Char('4')),
            Execute = () => SortBy(SortKey.Date),
        });
    }
}
