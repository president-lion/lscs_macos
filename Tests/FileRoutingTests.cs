using Lightspeed.Testing;
using Lightspeed.Core;
using Xunit;

namespace Lightspeed.Tests;

public sealed class FileRoutingTests
{
    private static readonly ProgramDefinition Editor = new()
    {
        Name = "Editor",
        Capabilities = new Capability[] { new Capability.OpensFiles("txt", "md") },
        Build = _ => { },
    };

    private static readonly ProgramDefinition Explorer = new()
    {
        Name = "Explorer",
        Capabilities = new Capability[] { new Capability.OpensFolders() },
        Build = _ => { },
    };

    private static FileRouter NewRouter() => new(new[] { Editor, Explorer });

    [Fact]
    public void FoldersGoToTheFolderOpeningProgram()
    {
        Assert.Equal(new OpenRoute.Internal("Explorer"),
            NewRouter().Resolve(TestPaths.Native(@"C:\Users"), isDirectory: true));
    }

    [Fact]
    public void FoldersAreUnresolvedWithoutAFolderProgram()
    {
        var router = new FileRouter(new[] { Editor });
        Assert.Null(router.Resolve(TestPaths.Native(@"C:\Users"), isDirectory: true));
    }

    private static readonly ProgramDefinition Terminal = new()
    {
        Name = "Terminal",
        Capabilities = new Capability[] { new Capability.OpensFolders(Priority: -1) },
        Build = _ => { },
    };

    [Fact]
    public void ARemoteFolderSkipsProgramsThatCannotListIt()
    {
        var eager = new ProgramDefinition
        {
            Name = "Terminal",
            Capabilities = new Capability[] { new Capability.OpensFolders(Priority: 5) },
            Build = _ => { },
        };
        var explorer = new ProgramDefinition
        {
            Name = "Explorer",
            Capabilities = new Capability[] { new Capability.OpensFolders { Remote = true } },
            Build = _ => { },
        };
        var router = new FileRouter(new[] { eager, explorer });

        Assert.Equal(new OpenRoute.Internal("Terminal"), router.Resolve(TestPaths.Native(@"C:\Users"), isDirectory: true));
        Assert.Equal(new OpenRoute.Internal("Explorer"), router.Resolve("nas:/music", isDirectory: true));
        Assert.Null(new FileRouter(new[] { eager }).Resolve("nas:/music", isDirectory: true));
    }

    [Fact]
    public void AFolderOverrideOutranksPriorityForThatFolderOnly()
    {
        var router = new FileRouter(new[] { Explorer, Terminal });
        router.SetFolderOverride(TestPaths.Native(@"C:\Src\"), new SavedOpener { Kind = OpenerKind.Internal, Program = "Terminal" });

        Assert.Equal(new OpenRoute.Internal("Terminal"), router.Resolve(TestPaths.Native(@"c:\src"), isDirectory: true));
        Assert.Equal(new OpenRoute.Internal("Explorer"), router.Resolve(TestPaths.Native(@"C:\Src\sub"), isDirectory: true));
        Assert.Null(router.FileOverrideFor(TestPaths.Native(@"C:\Src")));

        var restored = new FileRouter(new[] { Explorer, Terminal });
        restored.LoadSettings(router.ToSettings());
        Assert.Equal(new OpenRoute.Internal("Terminal"), restored.Resolve(TestPaths.Native(@"C:\Src"), isDirectory: true));

        // A program that went away falls through to the priorities.
        var without = new FileRouter(new[] { Explorer });
        without.LoadSettings(router.ToSettings());
        Assert.Equal(new OpenRoute.Internal("Explorer"), without.Resolve(TestPaths.Native(@"C:\Src"), isDirectory: true));
    }

    [Fact]
    public void RegistryMatchesByExtensionCaseInsensitively()
    {
        Assert.Equal(new OpenRoute.Internal("Editor"),
            NewRouter().Resolve(TestPaths.Native(@"C:\NOTES.TXT"), isDirectory: false));
    }

    [Fact]
    public void ExecutablesRunWhenNothingClaimsThem()
    {
        Assert.Equal(new OpenRoute.RunExecutable(),
            NewRouter().Resolve(TestPaths.Native(@"C:\tools\thing.exe"), isDirectory: false));
    }

    [Fact]
    public void UnknownExtensionsAreUnresolved()
    {
        Assert.Null(NewRouter().Resolve(TestPaths.Native(@"C:\data.xyz"), isDirectory: false));
        Assert.Null(NewRouter().Resolve(TestPaths.Native(@"C:\no-extension"), isDirectory: false));
    }

    [Fact]
    public void HigherPriorityBeatsRegistrationOrder()
    {
        var viewer = new ProgramDefinition
        {
            Name = "Viewer",
            Capabilities = new Capability[] { new Capability.OpensFiles(new[] { "txt" }, Priority: 5) },
            Build = _ => { },
        };
        var vault = new ProgramDefinition
        {
            Name = "Vault",
            Capabilities = new Capability[] { new Capability.OpensFolders(Priority: 5) },
            Build = _ => { },
        };
        var router = new FileRouter(new[] { Editor, Explorer, viewer, vault });

        Assert.Equal(new OpenRoute.Internal("Viewer"),
            router.Resolve(TestPaths.Native(@"C:\notes.txt"), isDirectory: false));
        Assert.Equal(new OpenRoute.Internal("Vault"),
            router.Resolve(TestPaths.Native(@"C:\Users"), isDirectory: true));
    }

    [Fact]
    public void EqualPrioritiesFallBackToRegistrationOrder()
    {
        var second = new ProgramDefinition
        {
            Name = "Second",
            Capabilities = new Capability[]
            {
                new Capability.OpensFiles("txt"),
                new Capability.OpensFolders(),
            },
            Build = _ => { },
        };
        var router = new FileRouter(new[] { Editor, Explorer, second });

        Assert.Equal(new OpenRoute.Internal("Editor"),
            router.Resolve(TestPaths.Native(@"C:\notes.txt"), isDirectory: false));
        Assert.Equal(new OpenRoute.Internal("Explorer"),
            router.Resolve(TestPaths.Native(@"C:\Users"), isDirectory: true));
    }

    [Fact]
    public void OverrideBeatsTheRegistry()
    {
        var router = NewRouter();
        router.SetOverride(".TXT", new SavedOpener { Kind = OpenerKind.External, Exe = TestPaths.Native(@"C:\np.exe") });

        Assert.Equal(new OpenRoute.External(TestPaths.Native(@"C:\np.exe")),
            router.Resolve(TestPaths.Native(@"C:\notes.txt"), isDirectory: false));
    }

    [Fact]
    public void OverrideNamingAMissingProgramFallsThrough()
    {
        var router = NewRouter();
        router.SetOverride("txt", new SavedOpener { Kind = OpenerKind.Internal, Program = "Gone" });

        Assert.Equal(new OpenRoute.Internal("Editor"),
            router.Resolve(TestPaths.Native(@"C:\notes.txt"), isDirectory: false));
    }

    [Fact]
    public void ClearedOverrideRestoresTheLadder()
    {
        var router = NewRouter();
        router.SetOverride("txt", new SavedOpener { Kind = OpenerKind.Executable });
        router.ClearOverride("txt");

        Assert.Equal(new OpenRoute.Internal("Editor"),
            router.Resolve(TestPaths.Native(@"C:\notes.txt"), isDirectory: false));
    }

    [Fact]
    public void AFileOverrideOutranksItsExtensionsAndIsCaseInsensitive()
    {
        var router = NewRouter();
        router.SetOverride("txt", new SavedOpener { Kind = OpenerKind.External, Exe = TestPaths.Native(@"C:\np.exe") });
        router.SetFileOverride(TestPaths.Native(@"C:\Notes.txt"), new SavedOpener { Kind = OpenerKind.Internal, Program = "Editor" });

        Assert.Equal(new OpenRoute.Internal("Editor"),
            router.Resolve(TestPaths.Native(@"C:\NOTES.TXT"), isDirectory: false));
        Assert.Equal(new OpenRoute.External(TestPaths.Native(@"C:\np.exe")),
            router.Resolve(TestPaths.Native(@"C:\other.txt"), isDirectory: false));

        router.ClearFileOverride(TestPaths.Native(@"c:\notes.txt"));
        Assert.Equal(new OpenRoute.External(TestPaths.Native(@"C:\np.exe")),
            router.Resolve(TestPaths.Native(@"C:\Notes.txt"), isDirectory: false));
    }

    [Fact]
    public void SettingsRoundTripPreservesOverrides()
    {
        var router = NewRouter();
        router.SetOverride("txt", new SavedOpener { Kind = OpenerKind.External, Exe = TestPaths.Native(@"C:\np.exe") });
        router.SetOverride("ogg", new SavedOpener { Kind = OpenerKind.Internal, Program = "Editor" });
        router.SetFileOverride(TestPaths.Native(@"C:\one.txt"), new SavedOpener { Kind = OpenerKind.Internal, Program = "Editor" });

        var restored = NewRouter();
        restored.LoadSettings(router.ToSettings());

        Assert.Equal(new OpenRoute.External(TestPaths.Native(@"C:\np.exe")),
            restored.Resolve(TestPaths.Native(@"C:\a.txt"), isDirectory: false));
        Assert.Equal(new OpenRoute.Internal("Editor"),
            restored.Resolve(TestPaths.Native(@"C:\a.ogg"), isDirectory: false));
        Assert.Equal(new OpenRoute.Internal("Editor"),
            restored.Resolve(TestPaths.Native(@"C:\one.txt"), isDirectory: false));
    }

    [Fact]
    public void ExecutableClassifierIsCaseInsensitiveAndDotless()
    {
        Assert.True(Executables.IsExecutablePath(TestPaths.Native(@"C:\SETUP.MSI")));
        Assert.True(Executables.IsExecutableExtension("bat"));
        Assert.False(Executables.IsExecutableExtension("ps1"));
        Assert.False(Executables.IsExecutablePath(TestPaths.Native(@"C:\readme")));
        Assert.Equal("txt", Executables.ExtensionOf(TestPaths.Native(@"C:\A.TXT")));
        Assert.Equal("", Executables.ExtensionOf(TestPaths.Native(@"C:\readme")));
    }

    /// <summary>A folder goes to Explorer whichever order the real
    /// programs loaded in: the player takes folders too, as playlists,
    /// and sits below by declared priority, not by luck.</summary>
    [Fact]
    public void ExplorerOutranksThePlayerForFoldersInEitherOrder()
    {
        using var index = new FileIndexService(Array.Empty<string>());
        var explorer = Lightspeed.Explorer.ExplorerProgram.Create(index);
        var player = Lightspeed.MediaPlayer.MediaPlayerProgram.Create(index);

        Assert.Equal(new OpenRoute.Internal("Explorer"),
            new FileRouter(new[] { player, explorer }).Resolve(@"C:Music", isDirectory: true));
        Assert.Equal(new OpenRoute.Internal("Explorer"),
            new FileRouter(new[] { explorer, player }).Resolve(@"C:Music", isDirectory: true));
    }
}
