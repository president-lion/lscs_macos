using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lightspeed.Core;

/// <summary>One file in a package: its path inside the package (forward
/// slashes) and the SHA-256 of its bytes, lowercase hex. The signed
/// manifest lists every file, which is what makes the signature cover
/// the code and not just the description of it.</summary>
public sealed class ManifestFile
{
    public string Path { get; set; } = "";
    public string Sha256 { get; set; } = "";

    /// <summary>Uncompressed, in bytes. Informational - the hash is
    /// what verifies - but signed with the rest, so the dialog can
    /// total it truthfully.</summary>
    public long Size { get; set; }
}

/// <summary>
/// What a package says about itself: the root-level <c>manifest.json</c>
/// of an <c>.lsi</c>, extracted beside the assembly on install and read
/// from there at every launch. Written by the packer, never by hand,
/// and signed: <c>manifest.sig</c> beside it is a trusted key's
/// signature over the manifest's exact bytes.
/// </summary>
public sealed class ProgramManifest
{
    /// <summary>The stable identity: the directory name under the
    /// programs root, and what user state will key on. Lowercase, no
    /// spaces; it never changes once a program has shipped.</summary>
    public string Key { get; set; } = "";

    /// <summary>Parsed by <see cref="System.Version"/>; the directory
    /// name under the key.</summary>
    public string Version { get; set; } = "";

    /// <summary>The file name of the assembly carrying
    /// <see cref="ProgramAssemblyAttribute"/>.</summary>
    public string Assembly { get; set; } = "";

    /// <summary>What the Programs page calls it before it is loaded -
    /// the display name of its main program, or the package's own name
    /// when it carries several.</summary>
    public string Name { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary>Who built it, as the project file says
    /// (<c>ProgramPublisher</c>). A claim the manifest makes and the
    /// signature vouches for.</summary>
    public string Publisher { get; set; } = "";

    /// <summary>Every file in the package, with its hash. Complete: a
    /// file in the package or the installed folder that is not listed
    /// here is a refusal, because the dependency resolver would load
    /// it.</summary>
    public List<ManifestFile> Files { get; set; } = new();
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ProgramManifest))]
public sealed partial class ProgramManifestJsonContext : JsonSerializerContext
{
}

/// <summary>
/// The <c>.lsi</c> container and the installed layout. An <c>.lsi</c>
/// is a zip with <c>manifest.json</c> and <c>manifest.sig</c> at its
/// root and the program's files beside them - nupkg, vsix, and crx are
/// all this, and <c>System.IO.Compression</c> is in the BCL, so there is
/// nothing to invent. Installation extracts it to
/// <c>&lt;root&gt;\&lt;key&gt;\&lt;version&gt;\</c>: the version in the
/// path is load-bearing, because a loaded assembly's file is locked on
/// Windows, so a new version must land in a path nobody holds. The
/// layout is the installed-state record; there is no second file to
/// keep in step with it.
///
/// Verification is the same check at both ends. A package: the
/// signature is a trusted key's over the manifest bytes - or the user
/// approved this unsigned manifest, or this key for this program (see
/// <see cref="PackageTrust.Origin"/>) - every entry is
/// in the manifest's file table, every listed file is present, and
/// each hashes to what the table says. An installed folder: the same,
/// over the files on disk, at every launch. A failure names its reason
/// and refuses; nothing is extracted or loaded past it. There is no
/// unchecked layout: a developer's build is a signed package too.
/// </summary>
public static class ProgramPackage
{
    public const string Extension = ".lsi";
    public const string ManifestFileName = "manifest.json";
    public const string SignatureFileName = "manifest.sig";

    /// <summary>The most a manifest or a signature may decompress to.
    /// Both are read whole before the signature says whether the
    /// package is ours, so a hostile one must not get to choose how
    /// much memory that takes. A manifest of a thousand files is about
    /// 175 KB, so this is room for some forty-five thousand: far more
    /// than a program with a large sound library comes to, and still
    /// nothing to hold in memory.</summary>
    public const int MaxManifestBytes = 8 * 1024 * 1024;

    public const int MaxSignatureBytes = 4096;

    /// <summary>Where installed programs live for this user.</summary>
    public static string DefaultRoot => Profile.User.Programs;

    // -- Reading --

    /// <summary>Read and verify a package's manifest without extracting
    /// anything, accepting only a package that needs nobody's word -
    /// CalmComputers', or from a key the user already trusted for it.
    /// Throws <see cref="InvalidDataException"/> for anything else: a
    /// package that is not one, an unsigned one, an untrusted key, a
    /// field missing, a version that does not parse, an entry not in
    /// the table, a listed file not in the zip. Hashes are checked at
    /// <see cref="Install"/>, as the bytes come out.</summary>
    public static ProgramManifest ReadManifest(string packagePath, PackageTrust trust)
    {
        var (manifest, origin) = Inspect(packagePath, trust);
        if (origin.NeedsApproval)
            throw new InvalidDataException(origin.Refusal);
        return manifest;
    }

    /// <summary>What <see cref="ReadManifest"/> checks, with the
    /// package's standing returned rather than enforced: an unsigned
    /// package, or one from a key not trusted for it, comes back with
    /// <see cref="PackageOrigin.NeedsApproval"/> set, for the install
    /// dialog to put to the user. A package that is damaged or
    /// tampered with still throws - there is nothing to approve.</summary>
    public static (ProgramManifest Manifest, PackageOrigin Origin) Inspect(
        string packagePath, PackageTrust trust)
    {
        using var archive = ZipFile.OpenRead(packagePath);
        return Inspect(archive, trust);
    }

    private static (ProgramManifest Manifest, PackageOrigin Origin) Inspect(
        ZipArchive archive, PackageTrust trust)
    {
        var manifestBytes = ReadEntry(archive, ManifestFileName, MaxManifestBytes)
            ?? throw new InvalidDataException($"no {ManifestFileName} at the package root");
        var manifest = Parse(manifestBytes);
        Validate(manifest);
        var signatureBytes = ReadEntry(archive, SignatureFileName, MaxSignatureBytes);
        var origin = trust.Origin(manifestBytes, manifest.Key,
            signatureBytes is null ? null : PackageTrust.Deserialize(signatureBytes));
        var listed = FileTable(manifest);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/'))
                continue;
            var name = NormalizePath(entry.FullName);
            if (name is ManifestFileName or SignatureFileName)
                continue;
            if (!listed.ContainsKey(name))
                throw new InvalidDataException($"{name} is not in the manifest");
        }
        foreach (var path in listed.Keys)
            if (archive.GetEntry(path) is null)
                throw new InvalidDataException($"{path} is listed but missing");
        return (manifest, origin);
    }

    /// <summary>An entry's bytes, or null when there is none. Reading
    /// stops one byte past <paramref name="limit"/> whatever the zip
    /// claims the size is, since the claim is the attacker's.</summary>
    private static byte[]? ReadEntry(ZipArchive archive, string name, int limit)
    {
        if (archive.GetEntry(name) is not { } entry)
            return null;
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > limit)
                throw new InvalidDataException($"{name} is too large");
        }
        return buffer.ToArray();
    }

    private static ProgramManifest Parse(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return JsonSerializer.Deserialize(bytes, ProgramManifestJsonContext.Default.ProgramManifest)
                ?? throw new InvalidDataException($"{ManifestFileName} is empty");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{ManifestFileName} is not valid: {e.Message}");
        }
    }

    /// <summary>The manifest's own consistency, shared by the package
    /// reader and the layout scan. Throws <see cref="InvalidDataException"/>.</summary>
    public static void Validate(ProgramManifest manifest)
    {
        if (manifest.Key.Length == 0)
            throw new InvalidDataException("the manifest names no key");
        if (manifest.Key.Any(c => char.IsWhiteSpace(c) || c == '\\' || c == '/' || c == '.')
            || manifest.Key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException($"\"{manifest.Key}\" is not a valid key");
        if (!System.Version.TryParse(manifest.Version, out _))
            throw new InvalidDataException($"\"{manifest.Version}\" is not a version");
        if (manifest.Assembly.Length == 0
            || manifest.Assembly != Path.GetFileName(manifest.Assembly))
            throw new InvalidDataException("the manifest names no assembly file");
    }

    /// <summary>The file table as a lookup, validated: a signed package
    /// lists every file with a safe relative path and a hash, and
    /// names its assembly among them.</summary>
    private static Dictionary<string, string> FileTable(ProgramManifest manifest)
    {
        if (manifest.Files.Count == 0)
            throw new InvalidDataException("the manifest lists no files");
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            var path = NormalizePath(file.Path);
            if (!IsSafeRelativePath(path))
                throw new InvalidDataException($"\"{file.Path}\" is not a safe path");
            if (path is ManifestFileName or SignatureFileName)
                throw new InvalidDataException($"the manifest lists {path}, which it must not");
            if (file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException($"{path} has no hash");
            if (!table.TryAdd(path, file.Sha256.ToLowerInvariant()))
                throw new InvalidDataException($"{path} is listed twice");
        }
        if (!table.ContainsKey(manifest.Assembly))
            throw new InvalidDataException($"{manifest.Assembly} is not in the manifest");
        return table;
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/');

    private static bool IsSafeRelativePath(string path)
    {
        if (path.Length == 0 || Path.IsPathRooted(path) || path.StartsWith('/'))
            return false;
        if (path.Contains(':'))
            return false;
        return path.Split('/').All(segment =>
            segment.Length > 0 && segment != "." && segment != ".."
            && segment.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
    }

    // -- Installing --

    /// <summary>Extract a verified package into the layout, returning
    /// the directory it now occupies. Every file is hashed as it comes
    /// out and compared to the manifest; a mismatch aborts and nothing
    /// lands. A directory already holding this version is never
    /// written into: the same bits (the signed file table is compared)
    /// is nothing to do, and that directory is returned; other bits
    /// land as the next generation of the version, in a path nothing
    /// in the process has ever loaded from. Throws
    /// <see cref="InvalidDataException"/> for a bad package, and for
    /// one that needs the user's word unless
    /// <paramref name="approved"/> says they gave it - in which case
    /// the approval is recorded once the files have landed, so the
    /// install loads at the next start too.</summary>
    public static string Install(
        string packagePath, string programsRoot, PackageTrust trust, bool approved = false)
    {
        using var archive = ZipFile.OpenRead(packagePath);
        var (manifest, origin) = Inspect(archive, trust);
        if (origin.NeedsApproval && !approved)
            throw new InvalidDataException(origin.Refusal);
        var target = Extract(archive, manifest, programsRoot, trust);
        if (origin.NeedsApproval)
            trust.Approve(manifest, origin);
        return target;
    }

    private static string Extract(
        ZipArchive archive, ProgramManifest manifest, string programsRoot, PackageTrust trust)
    {
        var table = FileTable(manifest);
        var generation = 1;
        foreach (var existing in Generations(programsRoot, manifest.Key, manifest.Version, trust))
        {
            if (existing.Manifest is { } present && SameFiles(present, manifest))
                return existing.Directory;
            generation = Math.Max(generation, existing.Generation + 1);
        }
        var target = InstallDirectory(programsRoot, manifest.Key, manifest.Version, generation);
        // Extract beside, then move in: a half-extracted directory is
        // never what the next launch finds.
        var staging = target + ".installing";
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        try
        {
            File.WriteAllBytes(Path.Combine(staging, ManifestFileName),
                ReadEntry(archive, ManifestFileName, MaxManifestBytes)!);
            if (ReadEntry(archive, SignatureFileName, MaxSignatureBytes) is { } signature)
                File.WriteAllBytes(Path.Combine(staging, SignatureFileName), signature);
            var sizes = manifest.Files.ToDictionary(
                f => NormalizePath(f.Path), f => f.Size, StringComparer.Ordinal);
            foreach (var (path, expected) in table)
            {
                // The signed size bounds the extraction: a file swapped
                // for a larger one fails at the first byte past it,
                // not when the disk is full.
                var size = sizes[path];
                long written = 0;
                var destination = Path.Combine(staging, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var entry = archive.GetEntry(path)!;
                using var source = entry.Open();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (var file = File.Create(destination))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        written += read;
                        if (written > size)
                            throw new InvalidDataException($"{path} is larger than its manifest says");
                        hash.AppendData(buffer, 0, read);
                        file.Write(buffer, 0, read);
                    }
                }
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) != expected)
                    throw new InvalidDataException($"{path} does not match its manifest hash");
                // The packer took each file's time from the build, and
                // the Programs page's "built" is read from it
                // (BuildStamp). Not signed, and nothing trusts it.
                File.SetLastWriteTimeUtc(destination, entry.LastWriteTime.UtcDateTime);
                RestoreExecutable(entry, destination);
            }
            Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
        return target;
    }

    /// <summary>Whether two manifests describe the same bytes: the
    /// same signed file table.</summary>
    public static bool SameFiles(ProgramManifest a, ProgramManifest b) =>
        a.Files.Count == b.Files.Count
        && a.Files.OrderBy(f => f.Path, StringComparer.Ordinal)
            .Zip(b.Files.OrderBy(f => f.Path, StringComparer.Ordinal))
            .All(pair => pair.First.Path == pair.Second.Path
                && string.Equals(pair.First.Sha256, pair.Second.Sha256, StringComparison.OrdinalIgnoreCase));

    /// <summary>The directories under a key holding one version, with
    /// the manifest of each that verifies as an installed folder does
    /// at launch - null for one that does not, so a damaged copy of
    /// the same bits is never the answer to an install, only a taken
    /// generation number.</summary>
    private static IEnumerable<(string Directory, int Generation, ProgramManifest? Manifest)>
        Generations(string programsRoot, string key, string version, PackageTrust trust)
    {
        var keyDirectory = Path.Combine(programsRoot, key);
        if (!Directory.Exists(keyDirectory))
            yield break;
        var wanted = System.Version.Parse(version);
        foreach (var directory in Directory.EnumerateDirectories(keyDirectory))
        {
            if (!TryParseDirectoryName(Path.GetFileName(directory), out var parsed, out var generation)
                || parsed != wanted)
                continue;
            ProgramManifest? manifest;
            try
            {
                manifest = ReadInstalledManifest(directory, trust);
            }
            catch (Exception e) when (e is IOException or InvalidDataException
                or JsonException or UnauthorizedAccessException)
            {
                manifest = null;
            }
            yield return (directory, generation, manifest);
        }
    }

    /// <summary>The first install of a version: <c>&lt;key&gt;\&lt;version&gt;\</c>.</summary>
    public static string VersionDirectory(string programsRoot, string key, string version) =>
        InstallDirectory(programsRoot, key, version, generation: 1);

    /// <summary>Where a generation of a version lives. The first is
    /// the bare version; every reinstall of the same version with
    /// other bits is the next generation, <c>&lt;version&gt;-&lt;n&gt;</c>,
    /// so no two installs ever share a path - the runtime caches a
    /// loaded image by path for as long as anything holds it, and a
    /// second load from the same path would get the old bytes.</summary>
    public static string InstallDirectory(string programsRoot, string key, string version, int generation) =>
        Path.Combine(programsRoot, key, DirectoryName(System.Version.Parse(version), generation));

    public static string DirectoryName(Version version, int generation) =>
        generation <= 1 ? version.ToString() : $"{version}-{generation}";

    /// <summary>Read a directory name back: a version, optionally
    /// followed by <c>-</c> and a generation of two or more.</summary>
    public static bool TryParseDirectoryName(string name, out Version version, out int generation)
    {
        version = null!;
        generation = 1;
        var dash = name.IndexOf('-');
        if (dash < 0)
            return System.Version.TryParse(name, out version!);
        return System.Version.TryParse(name[..dash], out version!)
            && int.TryParse(name[(dash + 1)..], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out generation)
            && generation >= 2;
    }

    // -- Packing --

    /// <summary>Build a package from a directory: every file under it
    /// goes in, hashed into the manifest, which is then signed and
    /// written beside its signature. What the signing tool and the
    /// tests both call; the manifest's file table is filled here, not
    /// by the caller. With no key the package is unsigned: it carries
    /// the file table all the same, so it installs intact, but only on
    /// the user's word, every version.</summary>
    public static void Pack(
        string sourceDirectory, ProgramManifest manifest, ECDsa? signingKey, string outputPath)
    {
        manifest.Files = new List<ManifestFile>();
        var files = Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToList();
        foreach (var file in files)
        {
            var relative = NormalizePath(Path.GetRelativePath(sourceDirectory, file));
            if (relative is ManifestFileName or SignatureFileName)
                continue;
            using var stream = File.OpenRead(file);
            manifest.Files.Add(new ManifestFile
            {
                Path = relative,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(stream)),
                Size = stream.Length,
            });
        }
        Validate(manifest);
        FileTable(manifest);
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(
            manifest, ProgramManifestJsonContext.Default.ProgramManifest);
        var signature = signingKey is null
            ? null
            : PackageTrust.Serialize(PackageTrust.Sign(signingKey, manifestBytes));

        // Written beside and moved into place, so a folder being
        // watched (ProgramWatch) never sees half a package under the
        // real name.
        var partial = outputPath + ".part";
        if (File.Exists(partial))
            File.Delete(partial);
        using (var archive = ZipFile.Open(partial, ZipArchiveMode.Create))
        {
            WriteEntry(archive, ManifestFileName, manifestBytes);
            if (signature is not null)
                WriteEntry(archive, SignatureFileName, signature);
            foreach (var file in manifest.Files)
                archive.CreateEntryFromFile(
                    Path.Combine(sourceDirectory, file.Path.Replace('/', Path.DirectorySeparatorChar)),
                    file.Path);
        }
        File.Move(partial, outputPath, overwrite: true);
    }

    /// <summary>Off Windows, a file the packer found executable - a
    /// command line a program carries, the binary in a plugin bundle -
    /// is made executable again, as the zip's Unix mode bits say (the
    /// packer's CreateEntryFromFile records them there). Only the
    /// execute bits, and only where the file is readable: the bytes are
    /// what is signed, and the mode adds nothing they don't.</summary>
    private static void RestoreExecutable(ZipArchiveEntry entry, string destination)
    {
        if (OperatingSystem.IsWindows())
            return;
        const int UserExecute = 0x40; // S_IXUSR, in the high 16 bits
        if (((entry.ExternalAttributes >> 16) & UserExecute) == 0)
            return;
        var mode = File.GetUnixFileMode(destination);
        if (mode.HasFlag(UnixFileMode.UserRead))
            mode |= UnixFileMode.UserExecute;
        if (mode.HasFlag(UnixFileMode.GroupRead))
            mode |= UnixFileMode.GroupExecute;
        if (mode.HasFlag(UnixFileMode.OtherRead))
            mode |= UnixFileMode.OtherExecute;
        File.SetUnixFileMode(destination, mode);
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        using var stream = archive.CreateEntry(name).Open();
        stream.Write(bytes);
    }

    // -- The layout --

    /// <summary>One installed program: a generation of a version
    /// present under its key, with the manifest it carries. Ordered by
    /// version, then generation - the order the loader tries them in,
    /// highest first.</summary>
    public sealed record Installed(
        string Key, Version Version, int Generation, string Directory, ProgramManifest Manifest)
        : IComparable<Installed>
    {
        public string AssemblyPath => Path.Combine(Directory, Manifest.Assembly);

        public int CompareTo(Installed? other) => other is null
            ? 1
            : Version.CompareTo(other.Version) is var byVersion && byVersion != 0
                ? byVersion
                : Generation.CompareTo(other.Generation);
    }

    /// <summary>Walk one root: every key directory, every parseable
    /// version under it, highest first within a key - the loader takes
    /// the first that loads, so a broken update falls back to the
    /// version before it. Every version is verified as a package is
    /// (signature, table, hashes, no strays). Directories that are
    /// not a version, or fail verification, are reported rather than
    /// skipped, so a damaged install is heard. A root that does not
    /// exist is simply empty - the recovery position.
    ///
    /// Verifying reads every file of every version, which is the cost
    /// of a scan: about a second for a few hundred megabytes that
    /// have been read before, and many times that for files only just
    /// written, each of which a virus scanner looks through the first
    /// time it is opened - eleven seconds for a package of three
    /// thousand sounds. <paramref name="onlyKey"/> keeps a scan made
    /// for one program to that program's directory.</summary>
    public static (IReadOnlyList<Installed> Installed, IReadOnlyList<ProgramRefusal> Refused)
        Scan(string programsRoot, PackageTrust trust, string? onlyKey = null)
    {
        var installed = new List<Installed>();
        var refused = new List<ProgramRefusal>();
        if (!Directory.Exists(programsRoot))
            return (installed, refused);
        foreach (var keyDirectory in Directory.EnumerateDirectories(programsRoot).Order())
        {
            var key = Path.GetFileName(keyDirectory);
            if (onlyKey is not null && !string.Equals(key, onlyKey, StringComparison.OrdinalIgnoreCase))
                continue;
            var versions = new List<Installed>();
            foreach (var versionDirectory in Directory.EnumerateDirectories(keyDirectory))
            {
                var name = Path.GetFileName(versionDirectory);
                // Staging and the stale bin are the installer's, not
                // versions.
                if (name.EndsWith(".installing", StringComparison.Ordinal) || name.StartsWith('.'))
                    continue;
                if (!TryParseDirectoryName(name, out var version, out var generation))
                {
                    refused.Add(new ProgramRefusal(key, name, "the version directory is not a version"));
                    continue;
                }
                ProgramManifest manifest;
                try
                {
                    manifest = ReadInstalledManifest(versionDirectory, trust);
                    CheckPlace(manifest, key, version);
                }
                catch (Exception e) when (e is IOException or InvalidDataException
                    or JsonException or UnauthorizedAccessException)
                {
                    refused.Add(new ProgramRefusal(key, name, e.Message));
                    continue;
                }
                versions.Add(new Installed(key, version, generation, versionDirectory, manifest));
            }
            installed.AddRange(versions.OrderDescending());
        }
        return (installed, refused);
    }

    /// <summary>An install sits where its manifest says: the key
    /// directory is its key and the version directory its version. The
    /// loader takes both from the folder names, so without this a
    /// signed package copied under another key, or under a higher
    /// version, would load as that program or outrank the real
    /// update.</summary>
    private static void CheckPlace(ProgramManifest manifest, string key, Version version)
    {
        if (!string.Equals(manifest.Key, key, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"installed under {key} but its manifest says {manifest.Key}");
        if (System.Version.Parse(manifest.Version) != version)
            throw new InvalidDataException(
                $"installed as version {version} but its manifest says {manifest.Version}");
    }

    private static ProgramManifest ReadInstalledManifest(string versionDirectory, PackageTrust trust)
    {
        var manifestPath = Path.Combine(versionDirectory, ManifestFileName);
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"no {ManifestFileName}");
        var manifestBytes = File.ReadAllBytes(manifestPath);
        var manifest = Parse(manifestBytes);
        Validate(manifest);
        var signaturePath = Path.Combine(versionDirectory, SignatureFileName);
        var origin = trust.Origin(manifestBytes, manifest.Key,
            File.Exists(signaturePath) ? PackageTrust.Deserialize(File.ReadAllBytes(signaturePath)) : null);
        if (origin.NeedsApproval)
            throw new InvalidDataException(origin.Refusal);
        var table = FileTable(manifest);
        foreach (var (path, expected) in table)
        {
            var file = Path.Combine(versionDirectory, path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(file))
                throw new InvalidDataException($"{path} is listed but missing");
            using var stream = File.OpenRead(file);
            if (Convert.ToHexStringLower(SHA256.HashData(stream)) != expected)
                throw new InvalidDataException($"{path} does not match its manifest hash");
        }
        foreach (var file in Directory.EnumerateFiles(versionDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = NormalizePath(Path.GetRelativePath(versionDirectory, file));
            if (relative is ManifestFileName or SignatureFileName)
                continue;
            if (!table.ContainsKey(relative))
                throw new InvalidDataException($"{relative} is not in the manifest");
        }
        return manifest;
    }

    /// <summary>Where a program's swept versions wait to be deleted:
    /// <c>&lt;key&gt;\.swept\</c>, a name no scan reads as a version.</summary>
    public const string SweptDirectoryName = ".swept";

    /// <summary>Remove every version directory under a root except the
    /// ones named (<c>ProgramLoader.DirectoriesToKeep</c> decides: the
    /// loaded install, the one below it, and anything newer) and
    /// anything that is not a version directory. Runs after loading,
    /// so the shell holds nothing it removes - but another process may:
    /// a DAW holds a plugin a program carries for as long as it likes,
    /// and Windows deletes a folder file by file, so a delete that
    /// meets the held file has already taken the manifest. So a
    /// version is first moved whole into the key's
    /// <see cref="SweptDirectoryName"/> folder, which Windows allows
    /// while a file in it is loaded, and deleted from there; what
    /// stays held stays there, out of every scan, and is tried again
    /// at the next sweep. A version that cannot even be moved is left
    /// whole for next time. Returns the versions it removed.</summary>
    public static IReadOnlyList<string> Sweep(string programsRoot, IEnumerable<string> keep)
    {
        var removed = new List<string>();
        if (!Directory.Exists(programsRoot))
            return removed;
        var kept = keep.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var keyDirectory in Directory.EnumerateDirectories(programsRoot))
        {
            var swept = Path.Combine(keyDirectory, SweptDirectoryName);
            foreach (var versionDirectory in Directory.EnumerateDirectories(keyDirectory))
            {
                if (kept.Contains(Path.GetFullPath(versionDirectory)))
                    continue;
                if (!TryParseDirectoryName(Path.GetFileName(versionDirectory), out _, out _))
                    continue;
                try
                {
                    Directory.CreateDirectory(swept);
                    Directory.Move(versionDirectory,
                        Path.Combine(swept, Path.GetFileName(versionDirectory) + "-" + Guid.NewGuid().ToString("N")));
                    removed.Add(versionDirectory);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
            if (!Directory.Exists(swept))
                continue;
            foreach (var waiting in Directory.EnumerateDirectories(swept))
                TryDelete(waiting);
            TryDelete(swept);
        }
        return removed;

        static void TryDelete(string directory)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
