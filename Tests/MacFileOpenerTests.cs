using Lightspeed.Core;
using Lightspeed.Files;
using Xunit;

namespace Lightspeed.Tests;

/// <summary>The macOS opener against the real system, as
/// <see cref="StartMenuTests"/> is the Windows one: what every Mac has
/// is enough to assert on - TextEdit, the applications folders, the
/// kind of a text file. Nothing is opened, and nothing goes to the
/// Trash.</summary>
public sealed class MacFileOpenerTests
{
    [Fact]
    public void TheApplicationsFoldersAreListedAsPrograms()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        var entries = new MacFileOpener().EnumerateStartMenu();

        var textEdit = Assert.Single(entries, entry => entry.Name == "TextEdit");
        Assert.Equal("/System/Applications/TextEdit.app", textEdit.AppId);
        Assert.True(textEdit.IsProgram);
        Assert.Contains(entries, entry => entry.Name == "Terminal");
        Assert.Equal(entries.Count, entries.Select(e => e.AppId).Distinct().Count());
    }

    [Fact]
    public void ATextFilesHandlersIncludeTextEdit()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        var handlers = new MacFileOpener().EnumerateHandlers("txt");

        Assert.Contains(handlers, h => h.Name == "TextEdit" && h.Exe.EndsWith("TextEdit.app") && !h.IsApplication);
        Assert.Empty(new MacFileOpener().EnumerateHandlers("lightspeed-nothing-opens-this"));
    }

    [Fact]
    public void AKindOfFileHasTheSystemsName()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        Assert.False(string.IsNullOrEmpty(ShellFileOps.FriendlyTypeName("txt")));
        Assert.True(char.IsUpper(ShellFileOps.FriendlyTypeName("txt")![0]));
        Assert.Null(ShellFileOps.FriendlyTypeName("lightspeed-nothing-opens-this"));
    }

    [Fact]
    public void AnApplicationIsRunNotBrowsed()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        var router = new FileRouter(Array.Empty<ProgramDefinition>());

        Assert.IsType<OpenRoute.RunExecutable>(router.Resolve("/Applications/Safari.app", isDirectory: true));
        Assert.IsType<OpenRoute.RunExecutable>(router.Resolve("/Users/me/build.command", isDirectory: false));
        Assert.Null(router.Resolve("/Users/me/Music", isDirectory: true));
    }
}
