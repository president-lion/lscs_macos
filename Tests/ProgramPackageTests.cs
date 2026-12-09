using System.IO.Compression;
using Lightspeed.Core;
using Lightspeed.Wikipedia;
using Xunit;

namespace Lightspeed.Tests;

/// <summary>The <c>.lsi</c> container and the layout it installs into,
/// end to end: a package built the way the packer builds it, installed,
/// scanned, loaded. Signature cases are <see cref="PackageSigningTests"/>.</summary>
public sealed class ProgramPackageTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "lightspeed-tests-" + Guid.NewGuid().ToString("N"));

    private readonly string _root;

    public ProgramPackageTests()
    {
        _root = Path.Combine(_dir, "programs");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string WikipediaAssembly => typeof(WikipediaEntry).Assembly.Location;

    private string Pack(string name, string version = "1.0.0", string key = "wikipedia")
    {
        var path = Path.Combine(_dir, name + ProgramPackage.Extension);
        TestSigning.Pack(path, WikipediaAssembly, key, version, "Wick");
        return path;
    }

    [Fact]
    public void TheManifestIsReadWithoutExtracting()
    {
        var manifest = ProgramPackage.ReadManifest(Pack("wick", "2.1.0"), TestSigning.Trust);
        Assert.Equal("wikipedia", manifest.Key);
        Assert.Equal("2.1.0", manifest.Version);
        Assert.Equal("Wick", manifest.Name);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void AScanForOneProgramReadsOnlyThatProgram()
    {
        ProgramPackage.Install(Pack("wick"), _root, TestSigning.Trust);
        var other = ProgramPackage.Install(Pack("other", key: "other"), _root, TestSigning.Trust);
        // Damage the other one: a scan of everything hears of it, and
        // a scan for the first neither reads it nor reports it.
        File.WriteAllText(Path.Combine(other, "stray.txt"), "x");

        var (installed, refused) = ProgramPackage.Scan(_root, TestSigning.Trust, "WIKIPEDIA");
        Assert.Equal("wikipedia", Assert.Single(installed).Key);
        Assert.Empty(refused);
        Assert.Equal("other", Assert.Single(ProgramPackage.Scan(_root, TestSigning.Trust).Refused).Key);
        Assert.Empty(ProgramPackage.Scan(_root, TestSigning.Trust, "nothing").Installed);
    }

    [Fact]
    public void OffWindowsAnExecutableFileIsExecutableOnceInstalled()
    {
        if (OperatingSystem.IsWindows())
            return;
        var staging = Path.Combine(_dir, "staging");
        Directory.CreateDirectory(staging);
        File.Copy(WikipediaAssembly, Path.Combine(staging, Path.GetFileName(WikipediaAssembly)));
        var tool = Path.Combine(staging, "tool");
        File.WriteAllText(tool, "#!/bin/sh\n");
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.WriteAllText(Path.Combine(staging, "notes.txt"), "plain");
        var package = Path.Combine(_dir, "tooled" + ProgramPackage.Extension);
        ProgramPackage.Pack(staging, new ProgramManifest
        {
            Key = "wikipedia", Version = "1.0.0", Assembly = Path.GetFileName(WikipediaAssembly), Name = "Wick",
            Publisher = "CalmComputers",
        }, TestSigning.Key, package);

        var directory = ProgramPackage.Install(package, _root, TestSigning.Trust);

        var installed = File.GetUnixFileMode(Path.Combine(directory, "tool"));
        Assert.True(installed.HasFlag(UnixFileMode.UserExecute));
        Assert.True(installed.HasFlag(UnixFileMode.OtherExecute));
        Assert.False(File.GetUnixFileMode(Path.Combine(directory, "notes.txt")).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public void InstallExtractsIntoTheLayoutAndTheResultLoads()
    {
        var directory = ProgramPackage.Install(Pack("wick", "1.2.3"), _root, TestSigning.Trust);

        Assert.Equal(ProgramPackage.VersionDirectory(_root, "wikipedia", "1.2.3"), directory);
        Assert.True(File.Exists(Path.Combine(directory, ProgramPackage.ManifestFileName)));
        Assert.False(Directory.Exists(directory + ".installing"));

        var (installed, refused) = ProgramPackage.Scan(_root, TestSigning.Trust);
        Assert.Empty(refused);
        var program = Assert.Single(installed);
        Assert.Equal(new Version(1, 2, 3), program.Version);
        Assert.Equal("Wick", program.Manifest.Name);
        Assert.True(File.Exists(program.AssemblyPath));
    }

    /// <summary>The same bits over a directory that no longer
    /// verifies is a repair, and lands as the next generation; the
    /// damaged one is refused by the scan as before and goes with the
    /// next sweep.</summary>
    [Fact]
    public void ReinstallingOverADamagedDirectoryLandsTheNextGeneration()
    {
        var package = Pack("wick");
        var directory = ProgramPackage.Install(package, _root, TestSigning.Trust);
        File.WriteAllText(Path.Combine(directory, "stray.txt"), "old");

        var repaired = ProgramPackage.Install(package, _root, TestSigning.Trust);
        Assert.Equal(Path.Combine(_root, "wikipedia", "1.0.0-2"), repaired);
        var (installed, refused) = ProgramPackage.Scan(_root, TestSigning.Trust);
        Assert.Equal(repaired, Assert.Single(installed).Directory);
        Assert.Equal("stray.txt is not in the manifest", Assert.Single(refused).Reason);
    }

    [Fact]
    public void TwoVersionsSitSideBySideAndTheHighestIsChosen()
    {
        ProgramPackage.Install(Pack("one", "1.0.0"), _root, TestSigning.Trust);
        ProgramPackage.Install(Pack("two", "1.10.0"), _root, TestSigning.Trust);
        ProgramPackage.Install(Pack("three", "1.9.0"), _root, TestSigning.Trust);

        var (installed, _) = ProgramPackage.Scan(_root, TestSigning.Trust);
        // Every version, highest first: the loader takes the first that
        // loads.
        Assert.Equal(
            new[] { new Version(1, 10, 0), new Version(1, 9, 0), new Version(1, 0, 0) },
            installed.Select(p => p.Version).ToArray());
        Assert.Equal(3, Directory.GetDirectories(Path.Combine(_root, "wikipedia")).Length);
    }

    [Fact]
    public void APackageWithoutAManifestIsRefused()
    {
        var path = Path.Combine(_dir, "bare" + ProgramPackage.Extension);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            archive.CreateEntryFromFile(WikipediaAssembly, Path.GetFileName(WikipediaAssembly));

        var e = Assert.Throws<InvalidDataException>(
            () => ProgramPackage.ReadManifest(path, TestSigning.Trust));
        Assert.Contains(ProgramPackage.ManifestFileName, e.Message);
        Assert.False(Directory.Exists(_root));
    }

    [Theory]
    [InlineData("", "1.0.0")]
    [InlineData("my program", "1.0.0")]
    [InlineData("up..there", "1.0.0")]
    [InlineData("wikipedia", "latest")]
    [InlineData("wikipedia", "")]
    public void ABadKeyOrVersionIsRefusedAtPacking(string key, string version)
    {
        // The packer validates before signing, so a bad manifest never
        // gets a signature.
        var path = Path.Combine(_dir, "bad" + ProgramPackage.Extension);
        Assert.Throws<InvalidDataException>(
            () => TestSigning.Pack(path, WikipediaAssembly, key, version, "Wick"));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AManifestThatIsNotJsonIsRefused()
    {
        var path = Path.Combine(_dir, "broken" + ProgramPackage.Extension);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry(ProgramPackage.ManifestFileName).Open());
            writer.Write("{ not json");
        }
        var e = Assert.Throws<InvalidDataException>(
            () => ProgramPackage.ReadManifest(path, TestSigning.Trust));
        Assert.Contains("not valid", e.Message);
    }

    /// <summary>Same version, other bits, with a package like the
    /// one the build emits: a rebuilt dependency beside the assembly.</summary>
    private string Rebuilt(string name, string version = "1.0.0")
    {
        var path = Path.Combine(_dir, name + ProgramPackage.Extension);
        TestSigning.Pack(path, WikipediaAssembly, "wikipedia", version, "Wick",
            extraFiles: new Dictionary<string, byte[]> { ["notes.txt"] = name.Select(c => (byte)c).ToArray() });
        return path;
    }

    /// <summary>The case that bit: the version's assembly is loaded,
    /// and the same version is installed again with other bits. The
    /// old directory is not touched - its file is locked, and the
    /// runtime would hand a second load from that path the old image
    /// anyway - so the new bits land as the next generation, and the
    /// scan ranks it first.</summary>
    [Fact]
    public void ReinstallingAVersionThatIsLoadedLandsTheNextGeneration()
    {
        var first = ProgramPackage.Install(Pack("wick"), _root, TestSigning.Trust);
        var services = Services();
        var loaded = new ProgramLoader(services).LoadAll(new[] { new ProgramRoot(_root) });
        Assert.Single(loaded);
        // Locked: the assembly is mapped by the loaded context. Windows
        // refuses the delete; macOS would allow it, so it is not tried
        // there, and what follows holds either way.
        if (OperatingSystem.IsWindows())
            Assert.ThrowsAny<Exception>(() => File.Delete(Path.Combine(first, "Lightspeed.Wikipedia.dll")));

        var second = ProgramPackage.Install(Rebuilt("rebuilt"), _root, TestSigning.Trust);
        var third = ProgramPackage.Install(Rebuilt("rebuilt-again"), _root, TestSigning.Trust);

        Assert.Equal(Path.Combine(_root, "wikipedia", "1.0.0-2"), second);
        Assert.Equal(Path.Combine(_root, "wikipedia", "1.0.0-3"), third);
        Assert.True(File.Exists(Path.Combine(first, "Lightspeed.Wikipedia.dll")));
        var (installed, refused) = ProgramPackage.Scan(_root, TestSigning.Trust);
        Assert.Empty(refused);
        Assert.Equal(new[] { third, second, first }, installed.Select(p => p.Directory));
        Assert.Equal(new[] { 3, 2, 1 }, installed.Select(p => p.Generation));
        Assert.All(installed, p => Assert.Equal(new Version(1, 0, 0), p.Version));
        loaded[0].Unload();
    }

    [Fact]
    public void InstallingTheSameBitsAgainLandsNothing()
    {
        var package = Pack("wick");
        var first = ProgramPackage.Install(package, _root, TestSigning.Trust);
        ProgramPackage.Install(Rebuilt("rebuilt"), _root, TestSigning.Trust);

        // The same table as generation 1: that directory is the answer.
        Assert.Equal(first, ProgramPackage.Install(package, _root, TestSigning.Trust));
        Assert.Equal(
            new[] { "1.0.0", "1.0.0-2" },
            Directory.GetDirectories(Path.Combine(_root, "wikipedia")).Select(Path.GetFileName).Order());
    }

    /// <summary>A program may carry a plugin that a DAW loads from its
    /// install and holds. Windows deletes a folder file by file, so a
    /// plain delete would take the manifest and leave the held file - a
    /// damaged install for every later scan. The sweep moves the
    /// version out of the layout whole, and finishes deleting it once
    /// nothing holds it.</summary>
    [Fact]
    public void ASweptVersionWithAHeldFileLeavesTheLayoutWholeAndGoesWhenReleased()
    {
        // A held file is Windows' case: macOS deletes a loaded library.
        if (!OperatingSystem.IsWindows())
            return;
        var first = ProgramPackage.Install(Pack("wick"), _root, TestSigning.Trust);
        var second = ProgramPackage.Install(Pack("wick-2", "2.0.0"), _root, TestSigning.Trust);
        // A native library loaded from the stale version, as a host loads a plugin.
        var plugin = Path.Combine(first, "plugin.dll");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), plugin);
        var handle = System.Runtime.InteropServices.NativeLibrary.Load(plugin);
        var swept = Path.Combine(_root, "wikipedia", ProgramPackage.SweptDirectoryName);
        try
        {
            Assert.Equal(first, Assert.Single(ProgramPackage.Sweep(_root, new[] { second })));
            Assert.False(Directory.Exists(first));
            Assert.True(Directory.Exists(swept));
            var scan = ProgramPackage.Scan(_root, TestSigning.Trust);
            Assert.Equal(second, Assert.Single(scan.Installed).Directory);
            Assert.Empty(scan.Refused);
        }
        finally
        {
            System.Runtime.InteropServices.NativeLibrary.Free(handle);
        }
        Assert.Empty(ProgramPackage.Sweep(_root, new[] { second }));
        Assert.False(Directory.Exists(swept));
    }

    [Fact]
    public void AGenerationIsNeverReusedOnceItHasBeenSwept()
    {
        var first = ProgramPackage.Install(Pack("wick"), _root, TestSigning.Trust);
        var second = ProgramPackage.Install(Rebuilt("rebuilt"), _root, TestSigning.Trust);

        // Generation 1 goes, as a sweep keeping only the loaded
        // generation would take it; the next install must still rank
        // above generation 2, so it cannot fall back to the bare name.
        Assert.Equal(first, Assert.Single(ProgramPackage.Sweep(_root, new[] { second })));
        var third = ProgramPackage.Install(Rebuilt("rebuilt-again"), _root, TestSigning.Trust);
        Assert.Equal(Path.Combine(_root, "wikipedia", "1.0.0-3"), third);
        Assert.Equal(third, ProgramPackage.Scan(_root, TestSigning.Trust).Installed[0].Directory);
    }

    [Fact]
    public void DirectoryNamesRoundTrip()
    {
        Assert.Equal("1.2.3", ProgramPackage.DirectoryName(new Version(1, 2, 3), 1));
        Assert.Equal("1.2.3-2", ProgramPackage.DirectoryName(new Version(1, 2, 3), 2));
        Assert.True(ProgramPackage.TryParseDirectoryName("1.2.3", out var version, out var generation));
        Assert.Equal((new Version(1, 2, 3), 1), (version, generation));
        Assert.True(ProgramPackage.TryParseDirectoryName("1.2.3-7", out version, out generation));
        Assert.Equal((new Version(1, 2, 3), 7), (version, generation));
        Assert.False(ProgramPackage.TryParseDirectoryName("1.2.3-1", out _, out _));
        Assert.False(ProgramPackage.TryParseDirectoryName("1.2.3-", out _, out _));
        Assert.False(ProgramPackage.TryParseDirectoryName("1.2.3-beta", out _, out _));
        Assert.False(ProgramPackage.TryParseDirectoryName("not-a-version", out _, out _));
    }

    private ProgramServices Services()
    {
        var settings = new SettingsService(new SettingsStore(Path.Combine(_dir, "settings")));
        var index = new FileIndexService();
        return new ProgramServices
        {
            Index = index,
            Subscriptions = new IndexSubscriptions(index, settings),
            IndexLog = new IndexLog(_dir),
            Settings = settings,
            ProgramsRoot = _root,
            Trust = TestSigning.Trust,
        };
    }

    [Fact]
    public void AVersionDirectoryLeftOverFromAnInterruptedInstallIsIgnored()
    {
        ProgramPackage.Install(Pack("wick"), _root, TestSigning.Trust);
        Directory.CreateDirectory(
            ProgramPackage.VersionDirectory(_root, "wikipedia", "2.0.0") + ".installing");

        var (installed, refused) = ProgramPackage.Scan(_root, TestSigning.Trust);
        Assert.Empty(refused);
        Assert.Equal(new Version(1, 0, 0), Assert.Single(installed).Version);
    }
}
