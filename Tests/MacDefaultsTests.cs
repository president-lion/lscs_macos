using Lightspeed.Core;
using Lightspeed.Home;
using Lightspeed.Testing;
using Srui;
using Xunit;

namespace Lightspeed.Tests;

/// <summary>Under the Mac convention the defaults that would land on a
/// key macOS or VoiceOver keeps move: system-wide ones off
/// Control+Option (VoiceOver's) to Shift+Command+Option, and Quit off
/// Command+Shift+Q (Log Out) to Command+Option+Q.</summary>
public sealed class MacDefaultsTests
{
    private static readonly KeyCombo MacSearch = new(Key.Space, Ctrl: true, Alt: true, Shift: true);

    [Fact]
    public void QuickSearchIsSystemWideOnShiftCommandOptionSpace()
    {
        using var ui = new ShellTestUi(HomeProgram.Create());
        ui.Host.KeyboardConvention = KeyboardConvention.Mac;
        ui.Spawn("Home");
        ui.Tick();
        Assert.True(ui.Hotkeys.Holds(MacSearch));
        Assert.False(ui.Hotkeys.Holds(KeyCombo.WinAlt(Key.Space)));
    }

    [Fact]
    public void OnWindowsItStaysOnWindowsAltSpace()
    {
        using var ui = new ShellTestUi(HomeProgram.Create());
        ui.Spawn("Home");
        ui.Tick();
        Assert.True(ui.Hotkeys.Holds(KeyCombo.WinAlt(Key.Space)));
    }

    [Fact]
    public void TheMacDefaultsAvoidWhatMacOSKeeps()
    {
        Assert.Equal(new KeyCombo(Key.Char('q'), Ctrl: true, Alt: true, Shift: false),
            SystemCombos.Quit(KeyboardConvention.Mac));
        Assert.Equal(KeyCombo.CtrlShift(Key.Char('q')), SystemCombos.Quit(KeyboardConvention.Windows));
        Assert.Equal(KeyCombo.WithWin(Key.Space), SystemCombos.Mark(KeyboardConvention.Mac));
        Assert.Equal(KeyCombo.WithCtrl(Key.Space), SystemCombos.Mark(KeyboardConvention.Windows));
    }
}
