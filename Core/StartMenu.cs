namespace Lightspeed.Core;

/// <summary>One thing the Windows Start menu lists: the name it is
/// shown under, and the id the shell's apps folder launches it by. For
/// a packaged app the id is its AppUserModelID ("...!App"); for a
/// program that declared one, that ("Microsoft.Office.WINWORD.EXE.15",
/// "Chrome"); for any other shortcut, its target - a path, often under
/// a known-folder GUID, or a URL.</summary>
public sealed record StartMenuEntry(string Name, string AppId)
{
    private static readonly string[] ProgramExtensions =
    {
        ".exe", ".com", ".bat", ".cmd", ".msc", ".cpl", ".app",
    };

    private static readonly string[] LinkSchemes = { "http", "https", "ms-windows-store" };

    /// <summary>Whether this is a program rather than one of the
    /// documents, folders, and web links installers leave beside one.
    /// The id decides: a target path is a program by its extension; a
    /// URL is a link when a browser or the Store would answer it and a
    /// program otherwise (steam://rungameid/... is a game); an id that
    /// is neither was declared by a program. An uninstaller is a
    /// program nobody searches for by name, so it is not one here.</summary>
    public bool IsProgram
    {
        get
        {
            if (Name.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase))
                return false;
            if (AppId.Contains('!'))
                return true;
            var scheme = AppId.IndexOf("://", StringComparison.Ordinal);
            if (scheme > 0)
                return !LinkSchemes.Contains(AppId[..scheme], StringComparer.OrdinalIgnoreCase);
            if (AppId.Contains('\\') || AppId.Contains('/'))
                return ProgramExtensions.Contains(
                    Path.GetExtension(AppId), StringComparer.OrdinalIgnoreCase);
            return true;
        }
    }
}

/// <summary>
/// What the Start menu lists, kept for the process. Asking Windows
/// takes about half a second, so it is never done on the app thread:
/// <see cref="RefreshInBackground"/> asks on a thread of its own, and
/// <see cref="Entries"/> is whatever the last answer was - null until
/// the first lands. The entry point starts the first one; after that a
/// read of a listing older than <see cref="Lifetime"/> starts the next,
/// so the listing is refreshed while someone is searching and at no
/// other time. A program installed a minute ago turns up a keystroke
/// late, which is the price of never enumerating per keystroke.
/// </summary>
public sealed class StartMenuCatalogue
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private readonly Func<IReadOnlyList<StartMenuEntry>> _enumerate;
    private readonly Func<long> _clock;
    private volatile IReadOnlyList<StartMenuEntry>? _entries;
    private long _listedAt;
    private int _refreshing;

    /// <param name="enumerate">Asks the OS:
    /// <see cref="IFileOpener.EnumerateStartMenu"/>.</param>
    /// <param name="clock">Milliseconds; tests supply one they can
    /// move.</param>
    public StartMenuCatalogue(
        Func<IReadOnlyList<StartMenuEntry>> enumerate, Func<long>? clock = null)
    {
        _enumerate = enumerate;
        _clock = clock ?? (() => Environment.TickCount64);
    }

    /// <summary>The last listing, or null when there has not been one.
    /// Nothing is listed on a read of null: a shell nobody warmed (a
    /// headless one) stays without a Start menu rather than growing a
    /// thread.</summary>
    public IReadOnlyList<StartMenuEntry>? Entries
    {
        get
        {
            var entries = _entries;
            if (entries is not null
                && _clock() - Interlocked.Read(ref _listedAt) >= Lifetime.TotalMilliseconds)
                RefreshInBackground();
            return entries;
        }
    }

    /// <summary>Whether the id is in the last listing; true while there
    /// is no listing to say otherwise.</summary>
    public bool Knows(string appId) => _entries is not { } entries
        || entries.Any(entry => string.Equals(entry.AppId, appId, StringComparison.OrdinalIgnoreCase));

    /// <summary>List now, on the calling thread. An enumeration that
    /// fails keeps the listing there was.</summary>
    public void Refresh()
    {
        try
        {
            _entries = _enumerate();
        }
        catch (Exception)
        {
            _entries ??= Array.Empty<StartMenuEntry>();
        }
        Interlocked.Exchange(ref _listedAt, _clock());
    }

    /// <summary>List on a thread of its own, one at a time. Apartment
    /// threaded, which is what the shell's folder objects expect.</summary>
    public void RefreshInBackground()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1)
            return;
        var thread = new Thread(() =>
        {
            try
            {
                Refresh();
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        })
        {
            IsBackground = true,
            Name = "Start menu listing",
        };
        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }
}
