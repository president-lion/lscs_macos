using Lightspeed.Testing;
using Lightspeed.Core;
using Lightspeed.Files;
using Lightspeed.MediaPlayer;
using Srui;
using Srui.Audio;
using Xunit;

namespace Lightspeed.Tests;

/// <summary>The Media Player, over a fake audio surface, which also
/// answers the duration probe. These batches are the record of what
/// the player says.</summary>
public sealed class MediaPlayerTests : IDisposable
{
    private readonly IndexSandbox _sandbox = new();
    private readonly Dictionary<string, ulong> _durations = new(StringComparer.OrdinalIgnoreCase);
    private ShellTestUi? _ui;
    private PlayerInstance? _player;

    public void Dispose() => _sandbox.Dispose();

    private string Root => _sandbox.Root;

    /// <summary>A one-byte file the fake audio service reports at the
    /// given length - before or after <see cref="Ui"/>.</summary>
    private string MakeTrack(string name, ulong durationMs)
    {
        var path = _sandbox.Bytes(name, new byte[] { 1 });
        _durations[path] = durationMs;
        if (_ui is { } ui)
            ui.Audio.Durations[path] = durationMs;
        return path;
    }

    /// <summary>Build the shell UI. The sandbox's index starts here,
    /// over whatever the test has put in the sandbox by now -
    /// production ordering (roots have their content before indexing
    /// starts); MakeTrack's files must not land in the walk-to-watcher
    /// gap, where they were sometimes never seen.</summary>
    private ShellTestUi Ui()
    {
        // Editor is a bare second program: somewhere to feed the
        // player from.
        _ui = new ShellTestUi(
            MediaPlayerProgram.Create(_sandbox.Index, created: player => _player = player),
            TestPrograms.Program("Editor"));
        foreach (var (path, ms) in _durations)
            _ui.Audio.Durations[path] = ms;
        return _ui;
    }

    private PlayerInstance Player => _player!;

    /// <summary>The player's settings document, off the shell: the same
    /// live object the instance writes, reachable with no instance.</summary>
    private MediaPlayerSettings Settings => _ui!.Shell.Settings.Get(
        MediaPlayerProgram.SettingsDocument, MediaPlayerJsonContext.Default.MediaPlayerSettings);

    /// <summary>The channel the player opened on the shell's fake audio
    /// service, or null when it never opened one.</summary>
    private FakeAudioChannel? Audio => _ui?.Audio.Channel;

    // -- Loading --

    [Fact]
    public void ARemoteFolderPlaysThroughTheCacheAndLearnsDurationsAsItGoes()
    {
        var remote = new FakeDrive("nas");
        remote.Bytes("music/b.mp3", new byte[] { 1 });
        remote.Bytes("music/a.mp3", new byte[] { 1 });
        remote.Bytes("music/empty.mp3", Array.Empty<byte>());
        _sandbox.Drives.Add(remote);
        _ui = new ShellTestUi(null, _sandbox.Drives,
            MediaPlayerProgram.Create(_sandbox.Index, created: player => _player = player));
        var ui = _ui;
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: "nas:/music");

        // Listed through the drive, sorted, the empty one skipped, no
        // probe: the first track was fetched inline and loaded from
        // the cache, and the channel's length became its duration.
        Assert.Equal(2, Player.TrackCount);
        var loaded = Assert.Single(Audio!.Loaded);
        Assert.StartsWith(_sandbox.Drives.CacheDirectory, loaded);
        Assert.EndsWith(".mp3", loaded);
        Assert.Equal("a.mp3, Media Player", ui.Host.Apps[0].Name);
        Assert.Contains("play", Audio.Calls);
        // The next track was prefetched into the cache in the background.
        ui.Until(() => remote.Calls.Count(c => c.StartsWith("download:")) == 2, "the prefetch");
        Assert.Contains("download:music/b.mp3", remote.Calls);
    }

    [Fact]
    public void ARemoteTrackThatLandsLateStartsPlayingWhenItDoes()
    {
        var remote = new FakeDrive("nas") { DialogAfterMs = 100 };
        remote.Bytes("slow.mp3", new byte[] { 1 });
        _sandbox.Drives.Add(remote);
        _ui = new ShellTestUi(null, _sandbox.Drives,
            MediaPlayerProgram.Create(_sandbox.Index, created: player => _player = player));
        var ui = _ui;
        remote.Hold();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: "nas:/slow.mp3");
        // Past the budget: the progress dialog is up over the player,
        // and nothing has loaded or played.
        ui.Expect("slow.mp3, Media Player", "Downloading slow.mp3 Cancel button");
        // No channel has even been opened: nothing to load yet.
        Assert.Null(Audio);

        remote.Release();
        // The landing loads, plays, and says so, in that one tick.
        ui.UntilHeard(u => u.StartsWith("Playing slow.mp3"), "the landing to play and announce");
        Assert.Single(Audio!.Loaded);
        Assert.Contains("play", Audio.Calls);
    }

    [Fact]
    public void FolderLoadsSortedWithProbedDurations()
    {
        MakeTrack("b.mp3", 60_000);
        MakeTrack("a.mp3", 30_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        Assert.Equal(_sandbox.Path("a.mp3"), Audio!.Loaded.Single());
        Assert.Contains("play", Audio.Calls);
        Assert.Equal("a.mp3, Media Player", ui.Host.Apps[0].Name);
    }

    [Fact]
    public void ZeroByteFilesAreRefusedAloud()
    {
        var path = _sandbox.Bytes("empty.mp3", Array.Empty<byte>());
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: path);
        // The refusal was stashed during construction (the app was not
        // yet foreground) and flushes on the first tick.
        ui.Wait(100);
        ui.Expect("empty.mp3 is 0 bytes");
        Assert.Null(Audio);
    }

    [Fact]
    public void M3uSkipsCommentsAndMissingFiles()
    {
        var real = MakeTrack("song.mp3", 45_000);
        var m3u = _sandbox.Path("list.m3u");
        File.WriteAllLines(m3u, new[]
        {
            "# a comment", "", real, _sandbox.Path("missing.mp3"),
        });
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: m3u);

        Assert.Equal(real, Audio!.Loaded.Single());
        // The playlist id is the file stem - a name, not a path, so it
        // persists in the playlist store.
        Player.SavePosition();
        Assert.True(Settings.PlaylistPositions.ContainsKey("list"));
    }

    [Fact]
    public void UnknownSavedPlaylistNameWarns()
    {
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: "no such playlist");
        ui.Wait(100);
        ui.Expect("No saved playlist named no such playlist");
    }

    // -- Transport --

    [Fact]
    public void PlayPauseCycleSpeaksTheSpecStrings()
    {
        MakeTrack("tune.mp3", 90_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: _sandbox.Path("tune.mp3"));

        Assert.True(ui.Press("ctrl+p"));
        ui.Expect("Paused");
        ui.Press("ctrl+p");
        ui.Expect("Playing tune.mp3");
    }

    [Fact]
    public void EmptyPlaylistRefusesTransport()
    {
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName);

        ui.Press("ctrl+p");
        ui.Expect("Playlist is empty");
    }

    [Fact]
    public void StopSpeaksAndForcesReloadOnNextPlay()
    {
        MakeTrack("tune.mp3", 90_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: _sandbox.Path("tune.mp3"));

        ui.Press("ctrl+shift+x");
        ui.Expect("Stopped");
        Assert.Contains("stop", Audio!.Calls);

        ui.Press("ctrl+p");
        Assert.Equal(2, Audio.Loaded.Count); // reloaded, not resumed
        ui.Expect("Playing tune.mp3");
    }

    [Fact]
    public void SkipAtTheEdgesSpeaksBoundaries()
    {
        MakeTrack("a.mp3", 10_000);
        MakeTrack("b.mp3", 10_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        ui.Press("ctrl+shift+left");
        ui.Expect("first track");
        ui.Press("ctrl+shift+right");
        ui.Expect("Playing b.mp3");
        ui.Press("ctrl+shift+right");
        ui.Expect("last track");
    }

    [Fact]
    public void VolumeStepsClampAndSpeakPercent()
    {
        MakeTrack("tune.mp3", 90_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: _sandbox.Path("tune.mp3"));

        ui.Press("ctrl+shift+up");
        ui.Expect("60%");
        Assert.Equal(60, Audio!.VolumePercent);
        for (var i = 0; i < 6; i++)
            ui.Press("ctrl+shift+up");
        ui.Expect("100%");
        Assert.Equal(100, Audio.VolumePercent);
    }

    [Fact]
    public void RateStepsBySemitoneAndTenthAndResets()
    {
        MakeTrack("tune.mp3", 90_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: _sandbox.Path("tune.mp3"));

        ui.Press("ctrl+shift+equals");
        ui.Expect("1.059 play rate");
        Assert.Equal(1.059463f, Audio!.Pitch, 5);
        ui.Press("ctrl+equals");
        ui.Expect("1.066 play rate");
        // Back down by the same steps lands on exactly 1 again,
        // less the tenth: no drift from the multiplications.
        for (var i = 0; i < 2; i++)
            ui.Press("ctrl+shift+minus");
        ui.Press("ctrl+minus");
        ui.Expect("0.944 play rate");
        ui.Press("ctrl+shift+equals");
        ui.Expect("1.000 play rate");
        Assert.Equal(1f, Audio.Pitch);
        ui.Press("ctrl+minus");
        ui.Press("ctrl+backspace");
        ui.Expect("1.000 play rate");
        Assert.Equal(1f, Audio.Pitch);
    }

    // -- Auto-advance --

    [Fact]
    public void AutoAdvanceAnnouncesAndStopsAtPlaylistEnd()
    {
        MakeTrack("a.mp3", 10_000);
        MakeTrack("b.mp3", 10_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        Audio!.AtEnd = true;
        ui.Wait(100);
        ui.Expect("Now playing b.mp3");
        Assert.Equal(2, Audio.Loaded.Count);

        Audio.AtEnd = true;
        ui.Wait(100);
        ui.Expect("End of playlist");
        Assert.Contains("pause", Audio.Calls);
    }

    [Fact]
    public void BackgroundedPlayerAdvancesSilentlyAndSpeaksOnReturn()
    {
        MakeTrack("a.mp3", 10_000);
        MakeTrack("b.mp3", 10_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        // Background the player behind a second hosted app.
        var player = ui.Host.Apps[0];
        var other = ui.Host.Add("Other");
        _ = new ListBox(other.App, "Elsewhere", new[] { "item" });
        ui.Host.Activate(other);

        // The track ends while backgrounded: the advance still
        // happens, but the announcement is held.
        Audio!.AtEnd = true;
        ui.Wait(100);
        Assert.Equal(2, Audio.Loaded.Count);
        ui.ExpectNoSpeech();

        // Returning to the player flushes it on the next tick.
        ui.Host.Activate(player);
        ui.Wait(100);
        ui.Expect("Now playing b.mp3");
    }

    [Fact]
    public void AutoAdvanceHonorsTheAnnouncementSetting()
    {
        MakeTrack("a.mp3", 10_000);
        MakeTrack("b.mp3", 10_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);
        Settings.AnnouncePlayback = false;

        Audio!.AtEnd = true;
        ui.Wait(100);
        ui.ExpectNoSpeech();
        Assert.Equal(2, Audio.Loaded.Count); // still advanced, silently
    }

    [Fact]
    public void SeekToEndHoldsAgainstAutoAdvance()
    {
        MakeTrack("a.mp3", 10_000);
        MakeTrack("b.mp3", 10_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        // Step up to "beginning or end" (index 6), then seek forward.
        for (var i = 0; i < 6; i++)
            ui.Press("ctrl+up");
        ui.Press("ctrl+right");

        Audio!.AtEnd = true;
        ui.Wait(100);
        Assert.Single(Audio.Loaded); // no advance: hold-at-end
    }

    // -- The merged timeline --

    [Fact]
    public void TimeSeekSpeaksGlobalPosition()
    {
        MakeTrack("a.mp3", 60_000);
        MakeTrack("b.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        ui.Press("ctrl+right"); // +10 s
        ui.Expect("10 seconds of 2 minutes 0 seconds");
        Assert.Equal(10_000UL, Audio!.PositionMs);
    }

    [Fact]
    public void SeekAcrossTheFileBoundaryLoadsTheNextFile()
    {
        MakeTrack("a.mp3", 15_000);
        MakeTrack("b.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        // Step to 1 minute, seek forward: 60 s lands 45 s into b.
        ui.Press("ctrl+up");
        ui.Press("ctrl+up");
        ui.Press("ctrl+right");

        Assert.Equal(2, Audio!.Loaded.Count);
        Assert.EndsWith("b.mp3", Audio.Loaded[1]);
        Assert.Equal(45_000UL, Audio.PositionMs);
        ui.Expect("1 minute 0 seconds of 1 minute 15 seconds");
    }

    [Fact]
    public void ChapterSeeksStayInTheSameFile()
    {
        // A chaptered playlist: same path, two chapters.
        var book = MakeTrack("book.m4a", 0);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName);
        Settings.SavedPlaylists["Book"] = new List<PlaylistEntry>
        {
            new(book, "Chapter One", 0, 60_000),
            new(book, "Chapter Two", 60_000, 60_000),
        };
        Player.LoadSavedPlaylist("Book");

        ui.Press("ctrl+shift+right"); // next chapter
        ui.Expect("Playing Chapter Two");
        // One load only: the chapter transition was an in-place seek
        // to the chapter's absolute offset.
        Assert.Single(Audio!.Loaded);
        Assert.Equal(60_000UL, Audio.PositionMs);
    }

    [Fact]
    public void SeekBackFromTheEndUsesTheEntryDuration()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: _sandbox.Path("a.mp3"));

        Audio!.AtEnd = true; // backend position now unreliable
        Audio.PositionMs = 0;
        ui.Press("ctrl+left"); // -10 s from the END

        // 60 s (entry duration) - 10 s = 50 s, and a reload (the
        // consumed channel cannot seek in place), and playback resumed.
        Assert.Equal(2, Audio.Loaded.Count);
        Assert.Equal(50_000UL, Audio.PositionMs);
        ui.Expect("50 seconds of 1 minute 0 seconds");
    }

    [Fact]
    public void SeekStepChangesSpeakTheStep()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        ui.Press("ctrl+up");
        ui.Expect("30 seconds");
        ui.Press("ctrl+down");
        ui.Expect("10 seconds");
        ui.Press("ctrl+down"); // clamped at the bottom
        ui.Expect("10 seconds");
    }

    // -- Persistence --

    [Fact]
    public void FilePositionsHonorTheThreshold()
    {
        var shortTrack = MakeTrack("short.mp3", 30_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: shortTrack);
        Settings.SavePositionFilesIndex = 2; // Longer than 1 minute

        Audio!.PositionMs = 20_000;
        Player.SavePosition();
        Assert.Empty(Settings.FilePositions); // 30 s < 1 min

        Settings.SavePositionFilesIndex = 1; // Always
        Player.SavePosition();
        var saved = Assert.Single(Settings.FilePositions);
        Assert.Equal(shortTrack, saved.Key);
        Assert.Equal(new SavedPosition(0, 20_000), saved.Value);
    }

    /// <summary>Close-time state is written while the channel is still
    /// alive: the shell reclaims a program's audio only after the
    /// instance's own close handlers have run, and the position comes
    /// out of the channel.</summary>
    [Fact]
    public void ClosingSavesThePositionBeforeTheChannelGoes()
    {
        var track = MakeTrack("long.mp3", 600_000);
        using var ui = Ui();
        var hosted = ui.Spawn(MediaPlayerProgram.ProgramName, argument: track)!;
        Settings.SavePositionFilesIndex = 1; // Always
        Audio!.PositionMs = 100_000;

        hosted.Close();

        var saved = Assert.Single(Settings.FilePositions);
        Assert.Equal(new SavedPosition(0, 100_000), saved.Value);
        Assert.True(Audio.IsDisposed);
    }

    [Fact]
    public void NeverMeansNever()
    {
        var track = MakeTrack("t.mp3", 600_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: track);

        Audio!.PositionMs = 100_000;
        Player.SavePosition(); // default index 0 = Never
        Assert.Empty(Settings.FilePositions);
    }

    [Fact]
    public void SavedPlaylistRoundTripRestoresPositionAndPlays()
    {
        MakeTrack("a.mp3", 60_000);
        MakeTrack("b.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        ui.Drain();
        Player.SavePlaylistAs("My Mix");
        ui.Expect("Saved My Mix");
        Audio!.PositionMs = 70_000; // 10 s into b
        Player.SavePosition();
        Player.SyncSettings();

        // A second instance resumes it by name. Its "Playing …"
        // announcement was stashed during construction (the app was
        // not yet foreground) and flushes on the first tick.
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: "My Mix");
        ui.Wait(100);
        ui.Expect("Playing b.mp3");
        Assert.EndsWith("b.mp3", Audio!.Loaded.Last());
        // Restored offset: 10 s into the entry.
        Assert.Equal(10_000UL, Audio.PositionMs);
    }

    [Fact]
    public void SavedPlaylistsSurfaceInSearch()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);
        Player.SavePlaylistAs("Evening Jazz");

        var provider = new PlaylistSearchProvider(ui.Shell.Settings);
        var result = Assert.Single(provider.Search("jazz"));
        Assert.Equal("Evening Jazz", result.Title);
        Assert.Equal("playlist", result.Category);
        Assert.Equal(new SearchAction.Spawn(MediaPlayerProgram.ProgramName, "Evening Jazz"),
            result.Action);
    }

    // -- FX --

    [Fact]
    public void AddEffectAppendsTheTransparentBandAndApplies()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        FocusEffectsList(ui);
        ui.Press("space");

        var fx = Assert.Single(Player.FxChain);
        Assert.Equal(FxKind.Band, fx.Kind);
        Assert.Equal(20, fx.Frequency);
        Assert.Equal(0, fx.GainDb);
        Assert.Contains(Audio!.Chains, chain => chain.Count == 1);
        // The editor dialog opened; its announcement is the whole
        // response - the list line it opened over stays quiet.
        ui.Expect("Type list Band alt t");
    }

    [Fact]
    public void FxCommandKeysAreScopedToTheEffectsList()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);
        FocusEffectsList(ui);
        ui.Press("space");
        ui.Press("escape"); // close the editor

        // Off the list, Delete is not a chain command.
        ui.Press("shift+tab");
        ui.Press("delete");
        Assert.Single(Player.FxChain);

        // Back on it, Delete removes - no "Removed" announcement; the
        // landing speaks, here the now-empty chain.
        ui.Press("tab");
        ui.Press("delete");
        ui.Expect("empty");
        Assert.Empty(Player.FxChain);
    }

    [Fact]
    public void DeletingTheTopEffectSpeaksItsSuccessor()
    {
        // Regression: the item text reads live from the chain, so the
        // refresh after a top delete compared the new first effect
        // against itself and said nothing.
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);
        FocusEffectsList(ui);
        foreach (var _ in "ab")
        {
            ui.Press("space");
            ui.Press("escape");
        }
        Player.SetFxAt(1, new FxDef { Kind = FxKind.Lowpass, Frequency = 800, Order = 4 });
        ui.Press("ctrl+home"); // select the first effect

        ui.Press("delete");
        ui.Expect("Lowpass: 800 Hz, 24 dB/oct 1 of 1");
        Assert.Equal(FxKind.Lowpass, Assert.Single(Player.FxChain).Kind);
    }

    [Fact]
    public void ShiftArrowsReorderTheChain()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);
        FocusEffectsList(ui);
        foreach (var _ in "ab")
        {
            ui.Press("space");
            ui.Press("escape");
        }
        Player.SetFxAt(1, new FxDef { Kind = FxKind.Lowpass, Frequency = 800, Order = 4 });
        ui.Press("ctrl+home"); // select the first effect

        ui.Press("shift+down");
        // The landing line carries the new position; nothing repeats it.
        ui.Expect("Band: 20 Hz, 0 dB, Q 1 2 of 2");
        Assert.Equal(FxKind.Lowpass, Player.FxChain[0].Kind);
        Assert.Equal(FxKind.Band, Player.FxChain[1].Kind);

        // The selection rode along; the boundary refuses politely.
        ui.Press("shift+down");
        ui.Expect("Already last");

        ui.Press("shift+up");
        ui.Expect("Band: 20 Hz, 0 dB, Q 1 1 of 2");
        Assert.Equal(FxKind.Band, Player.FxChain[0].Kind);
    }

    [Fact]
    public void AltShortcutsJumpToTransportAndVolume()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        Assert.True(ui.Press("alt+v"));
        ui.Expect("Volume slider 50% alt v");

        Assert.True(ui.Press("alt+p"));
        ui.Expect("Pause button alt p");

        // The list jumps: seek step (still resting-named - no tick has
        // relabeled it with the position), playlist, and effects.
        Assert.True(ui.Press("alt+t"));
        ui.Expect("Seek Step list 10 seconds alt t");

        Assert.True(ui.Press("alt+l"));
        ui.Expect("Playlist list a.mp3 (playing) 1 of 1 alt l");

        Assert.True(ui.Press("alt+f"));
        ui.Expect("Effects list empty alt f");
    }

    [Fact]
    public void FxEditorAltShortcutsJumpToVisibleParametersOnly()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);
        FocusEffectsList(ui);
        ui.Press("space"); // add Band, open editor

        Assert.True(ui.Press("alt+f"));
        ui.Expect("Frequency (Hz) edit selected 20 alt f");
        Assert.True(ui.Press("alt+g"));
        ui.Expect("Gain (dB) edit selected 0 alt g");
        Assert.True(ui.Press("alt+q"));
        ui.Expect("Q edit selected 1 alt q");

        // A Band shows no wet field; its shortcut is inert.
        ui.Press("alt+w");
        ui.ExpectNoSpeech();
    }

    [Fact]
    public void PlainPAnnouncesThePosition()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        ui.Press("p");
        ui.Expect("0 seconds of 1 minute 0 seconds");
    }

    [Fact]
    public void RemovingTheLastEffectFromTheEffectsListSpeaksAndSurvives()
    {
        // Regression: with the effects list focused, removing the last
        // effect shrank the chain before the list swap, and the list
        // engine's spoken-delta read of the outgoing selection indexed
        // past the end.
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);
        FocusEffectsList(ui);
        ui.Press("space");
        ui.Press("escape"); // close the editor

        ui.Press("delete");

        // The list swap does the speaking (the chain is now empty).
        ui.Expect("empty");
        Assert.Empty(Player.FxChain);
    }

    [Fact]
    public void NewFxKindsMapToSoundEffects()
    {
        var reverb = new FxDef { Kind = FxKind.Reverb, IrPath = TestPaths.Native(@"C:\irs\hall.wav"), Wet = 0.5 };
        var soundReverb = Assert.IsType<SoundEffect.Reverb>(reverb.ToSoundEffect());
        Assert.Equal(TestPaths.Native(@"C:\irs\hall.wav"), soundReverb.IrPath);
        Assert.Equal(0.5, soundReverb.Wet);
        Assert.Equal("Reverb: hall, wet 0.5, decay 1", reverb.Summary);
        Assert.Equal(
            "Reverb: built-in IR, wet 0.3, decay 1",
            new FxDef { Kind = FxKind.Reverb }.Summary);

        var delay = new FxDef { Kind = FxKind.Delay, DelayMs = 250 };
        Assert.Equal(250, Assert.IsType<SoundEffect.Delay>(
            delay.ToSoundEffect()).DelayMs);
        Assert.IsType<SoundEffect.Distortion>(
            new FxDef { Kind = FxKind.Distortion }.ToSoundEffect());
        Assert.IsType<SoundEffect.Eq>(
            new FxDef { Kind = FxKind.Eq }.ToSoundEffect());
    }

    [Fact]
    public void ReverbAppliesLiveWithItsImpulseResponse()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        Player.AddEffect();
        Player.SetFxAt(0, new FxDef { Kind = FxKind.Reverb, IrPath = TestPaths.Native(@"C:\irs\hall.wav") });

        var applied = Assert.IsType<SoundEffect.Reverb>(
            Assert.Single(Audio!.Chains.Last()));
        Assert.Equal(TestPaths.Native(@"C:\irs\hall.wav"), applied.IrPath);
    }

    [Fact]
    public void TheIrPickerFeedsTheReverbFromTheOpenDialog()
    {
        MakeTrack("a.mp3", 60_000);
        MakeTrack("hall.wav", 1_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);

        // Add an effect and switch its type to Reverb (index 9).
        FocusEffectsList(ui);
        ui.Press("space");
        for (var i = 0; i < 9; i++)
            ui.Press("down");
        ui.Expect("Reverb");

        // Walk past wet and dry to the IR picker and open the shared
        // file dialog.
        ui.Press("tab");
        ui.Expect("Wet (0 to 1) edit selected 0.3 alt w");
        ui.Press("tab");
        ui.Expect("Dry (0 to 1) edit selected 0.7 alt d");
        ui.Press("tab");
        ui.Expect("Impulse response: built-in IR button alt i");
        ui.Press("enter");
        ui.Expect($"{Path.GetFileName(Root)} list a.mp3 1 of 2");

        // Pick hall.wav; the editor applies it live.
        ui.Press("h");
        ui.Expect("hall.wav 2 of 2");
        ui.Press("enter");

        var applied = Assert.IsType<SoundEffect.Reverb>(
            Assert.Single(Audio!.Chains.Last()));
        Assert.Equal(_sandbox.Path("hall.wav"), applied.IrPath);
        Assert.Contains(Player.FxChain, fx => fx.IrPath is not null);
    }

    [Fact]
    public void FxChainPersistsUnderThePlaylistName()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);
        Player.SavePlaylistAs("Mix");
        Player.AddEffect();

        Assert.True(Settings.PlaylistFxChains.ContainsKey("Mix"));

        // Reloading the playlist restores the chain and re-applies it.
        Player.LoadSavedPlaylist("Mix");
        Assert.Single(Player.FxChain);
        Assert.Contains(Audio!.Chains, chain => chain.Count == 1);
    }

    [Fact]
    public void FxChainPersistsUnderAFolderAndLoadsWithIt()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);
        Player.AddEffect();
        Assert.True(Settings.PlaylistFxChains.ContainsKey(Root));

        // The next open of the folder is a new instance on the same
        // document; the chain comes back and is applied.
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);
        Assert.Single(Player.FxChain);
        Assert.Contains(Audio!.Chains, chain => chain.Count == 1);
    }

    [Fact]
    public void ASingleFileKeepsNoFxChain()
    {
        var track = MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: track);
        Player.AddEffect();

        Assert.Single(Player.FxChain);
        Assert.Contains(Audio!.Chains, chain => chain.Count == 1);
        Assert.Empty(Settings.PlaylistFxChains);
    }

    [Fact]
    public void LoadFailureSpeaksAndClearsPlaying()
    {
        MakeTrack("a.mp3", 60_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName);
        Settings.SavedPlaylists["Mix"] = new List<PlaylistEntry>
        {
            new(_sandbox.Path("a.mp3"), "a.mp3", 0, 60_000),
        };
        ui.Audio.FailNextLoad = true;

        ui.Drain();
        Player.LoadSavedPlaylist("Mix");
        // No "Playing" over the failure: the track did not load.
        ui.Expect("fake load failure");
    }

    [Fact]
    public void AddFilesOpensInAndRemembersTheLastFolder()
    {
        var albums = _sandbox.Folder("albums");
        var track = MakeTrack(Path.Combine("albums", "song.mp3"), 30_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName);
        Settings.LastFolder = Root;

        Assert.True(ui.Press("ctrl+o"));
        // The dialog opened in the remembered root, whose only entry
        // is the albums folder: Enter browses in, Enter picks song.mp3.
        ui.Expect($"{Path.GetFileName(Root)} list albums 1 of 1");
        ui.Press("enter");
        ui.Press("enter");

        Assert.Equal(track, Audio!.Loaded.Single());
        // The picked file's folder is the next start folder.
        Assert.Equal(albums, Settings.LastFolder);
    }

    // -- Helpers --

    /// <summary>Jump focus onto the effects list by its mnemonic.</summary>
    private static void FocusEffectsList(ShellTestUi ui)
    {
        Assert.True(ui.Press("alt+f"));
        ui.Expect("Effects list empty alt f");
    }

    // -- Opened files while running --

    [Fact]
    public void IgnoringPlayerLetsANewOneOpen()
    {
        var a = MakeTrack("a.mp3", 30_000);
        var b = MakeTrack("b.mp3", 30_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: a);

        ui.Spawn(MediaPlayerProgram.ProgramName, argument: b);

        Assert.Equal(2, ui.Shell.InstancesOf(MediaPlayerProgram.ProgramName).Count());
    }

    [Fact]
    public void AddingPlayerAppendsWithoutChangingWhatPlays()
    {
        var a = MakeTrack("a.mp3", 30_000);
        var b = MakeTrack("b.mp3", 30_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: a);
        ui.Drain();
        Player.SetOpeningMode(OpeningMode.Add);
        ui.Expect("Adding opened files");

        ui.Spawn(MediaPlayerProgram.ProgramName, argument: b);
        ui.Expect("Sent to a.mp3, Media Player, adding");

        Assert.Single(ui.Shell.InstancesOf(MediaPlayerProgram.ProgramName));
        Assert.Equal(2, Player.TrackCount);
        Assert.Equal(a, Audio!.Loaded.Single());
    }

    [Fact]
    public void AddAndPlayPlayerAppendsAndStartsTheNewTrack()
    {
        var a = MakeTrack("a.mp3", 30_000);
        var b = MakeTrack("b.mp3", 30_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: a);
        ui.Drain();
        Player.SetOpeningMode(OpeningMode.AddAndPlay);
        ui.Expect("Adding and playing opened files");
        var player = ui.Host.Apps[0];
        ui.Spawn("Editor");

        ui.Spawn(MediaPlayerProgram.ProgramName, argument: b);
        ui.Expect("Sent to b.mp3, Media Player, adding and playing");

        Assert.False(player.IsActive);
        Assert.Equal(2, Player.TrackCount);
        Assert.Equal(b, Audio!.Loaded.Last());
        // The playing announcement follows the background rule: it
        // waits for the player's next foreground tick.
        ui.Shell.Activate(player);
        ui.Drain();
        ui.Wait(100);
        ui.Expect("Playing b.mp3");
    }

    [Fact]
    public void ReplacingPlayerDiscardsThePlaylistForTheNewOne()
    {
        var a = MakeTrack("a.mp3", 30_000);
        var b = MakeTrack("b.mp3", 30_000);
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: a);
        ui.Drain();
        Player.SetOpeningMode(OpeningMode.Replace);

        ui.Spawn(MediaPlayerProgram.ProgramName, argument: b);

        Assert.Single(ui.Shell.InstancesOf(MediaPlayerProgram.ProgramName));
        Assert.Equal(1, Player.TrackCount);
        Assert.Equal("b.mp3", Player.CurrentTrackName);
        Assert.Equal(b, Audio!.Loaded.Last());
    }

    [Fact]
    public void AddingPlayerTakesAWholeFolderAndASavedPlaylist()
    {
        MakeTrack("a.mp3", 30_000);
        MakeTrack("b.mp3", 30_000);
        using var ui = Ui();
        Settings.SavedPlaylists["mix"] = new List<PlaylistEntry>
        {
            new(_sandbox.Path("a.mp3"), "a.mp3", 0, 30_000),
        };
        ui.Spawn(MediaPlayerProgram.ProgramName);
        ui.Drain();
        Player.SetOpeningMode(OpeningMode.Add);

        ui.Spawn(MediaPlayerProgram.ProgramName, argument: Root);
        Assert.Equal(2, Player.TrackCount);
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: "mix");
        Assert.Equal(3, Player.TrackCount);

        // Not a file, folder, or playlist: declined, so a new player
        // opens and says so.
        ui.Spawn(MediaPlayerProgram.ProgramName, argument: "no such playlist");
        Assert.Equal(2, ui.Shell.InstancesOf(MediaPlayerProgram.ProgramName).Count());
    }

    [Fact]
    public void NewPlayersStartInTheDefaultOpeningMode()
    {
        using var ui = Ui();
        Settings.DefaultOpeningMode = OpeningMode.AddAndPlay;

        ui.Spawn(MediaPlayerProgram.ProgramName);

        Assert.Equal(OpeningMode.AddAndPlay, Player.OpeningMode);
        Assert.Equal("Media Player, adding and playing", ui.Host.Apps[0].Name);
    }

    [Fact]
    public void OpeningModeIsSetFromThePalette()
    {
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName);

        ui.Press("ctrl+shift+p");
        ui.Type("replace pl");
        ui.Expect("Opened Files: Replace Playlist 1 of 1");
        ui.Press("enter");
        ui.Expect("Replacing the playlist with opened files", "Play button alt p");

        Assert.Equal(OpeningMode.Replace, Player.OpeningMode);
    }

    // -- Declared settings --

    /// <summary>The descriptors edit the shared document the running
    /// player reads, so a change applies at once, and the choices
    /// map both ways.</summary>
    [Fact]
    public void DeclaredSettingsEditTheLiveDocument()
    {
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName);
        var declared = MediaPlayerProgram.DeclareSettings(ui.Shell)
            .ToDictionary(d => d.Name, d => d);
        Assert.Equal(4, declared.Count);

        var playlists = (SettingDescriptor.Toggle)declared["Remember position in saved playlists"];
        Assert.True(playlists.Get());
        Assert.Null(playlists.Set(false));
        Assert.False(Settings.SavePositionPlaylists);

        var files = (SettingDescriptor.Choice)declared["Remember position in individual files"];
        Assert.Equal(PlayerInstance.FilePositionOptions, files.Options());
        Assert.Equal(0, files.Get());
        files.Set(3);
        Assert.Equal(3, Settings.SavePositionFilesIndex);

        var announce = (SettingDescriptor.Toggle)declared["Announce when playing file changes"];
        announce.Set(false);
        Assert.False(Settings.AnnouncePlayback);

        var opening = (SettingDescriptor.Choice)declared["Opened files, for new players"];
        Assert.Equal(new[] { "Ignore", "Add to Playlist", "Add and Play", "Replace Playlist" },
            opening.Options());
        Assert.Equal(0, opening.Get());
        opening.Set(2);
        Assert.Equal(OpeningMode.AddAndPlay, Settings.DefaultOpeningMode);
        Assert.Equal(2, opening.Get());
    }

    [Fact]
    public void ClearingSavedPositionsIsAPaletteCommand()
    {
        using var ui = Ui();
        ui.Spawn(MediaPlayerProgram.ProgramName);
        Settings.FilePositions["x.mp3"] = new SavedPosition(0, 5_000);
        Settings.PlaylistPositions["mix"] = new SavedPosition(1, 5_000);

        ui.Press("ctrl+shift+p");
        ui.Type("clear saved file");
        ui.Expect("Clear Saved File Positions 1 of 1");
        ui.Press("enter");
        ui.Expect("Cleared 1 saved file positions", "Play button alt p");

        Assert.Empty(Settings.FilePositions);
        Assert.Single(Settings.PlaylistPositions);
    }
}
