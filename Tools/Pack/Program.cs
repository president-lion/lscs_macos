// The packer and signer. See Pack.csproj.
//
//   Pack keygen [name]
//       Create a signing key in Windows key storage, non-exportable
//       (on macOS, a file only the user can read: MacKeyFile), and print
//       the line to add to PackageTrust.CalmComputersKeys. Fails if the
//       key exists; delete it through certmgr or `certutil -delkey` (on
//       macOS, delete the file) if it must be replaced.
//   Pack show [name]
//       Print the public key and id of the existing key.
//   Pack pack <publishDir> <key> <version> <assembly> <name> <description> <publisher> <output> [keyName]
//       Hash the directory into a manifest, sign it, write the .lsi.

using System.Runtime.Versioning;
using System.Security.Cryptography;
using Lightspeed.Core;

// The key lives in Windows key storage, or on macOS in a file only the
// user can read (MacKeyFile).
[assembly: SupportedOSPlatform("windows")]
[assembly: SupportedOSPlatform("macos")]

const string DefaultKeyName = "Lightspeed Signing";


try
{
    return args switch
    {
        ["keygen", ..] => Keygen(args.Length > 1 ? args[1] : DefaultKeyName),
        ["show", ..] => Show(args.Length > 1 ? args[1] : DefaultKeyName),
        ["pack", var dir, var key, var version, var assembly, var name, var description, var publisher, var output]
            => Pack(dir, key, version, assembly, name, description, publisher, output, DefaultKeyName),
        ["pack", var dir, var key, var version, var assembly, var name, var description, var publisher, var output, var keyName]
            => Pack(dir, key, version, assembly, name, description, publisher, output, keyName),
        _ => Usage(),
    };
}
catch (Exception e) when (e is CryptographicException or IOException or InvalidDataException)
{
    Console.Error.WriteLine($"Pack: {e.Message}");
    return 1;
}

static int Usage()
{
    Console.Error.WriteLine(
        "usage: Pack keygen [name] | Pack show [name] | Pack pack <publishDir> <key> <version> <assembly> <name> <description> <publisher> <output> [keyName]");
    return 2;
}

static int Keygen(string keyName)
{
    if (OperatingSystem.IsMacOS())
    {
        var file = MacKeyFile(keyName);
        if (File.Exists(file))
        {
            Console.Error.WriteLine($"Pack: a key named \"{keyName}\" already exists; `Pack show` prints it.");
            return 1;
        }
        // macOS has no store a build can sign from without the user
        // answering a question: the keychain asks whenever a program
        // other than the one that made the item reads it, and the
        // packer runs under whichever dotnet the build has. So the
        // private half is a file only this user can read, as an SSH
        // key is.
        using var made = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using (var stream = new FileStream(file, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        using (var writer = new StreamWriter(stream))
            writer.Write(made.ExportPkcs8PrivateKeyPem());
        Print(made, keyName);
        Console.WriteLine();
        Console.WriteLine($"The private key is {file}; keep it, and keep it to yourself.");
        Console.WriteLine("Add the base64 line to PackageTrust.CalmComputersKeys in Core/PackageSigning.cs.");
        return 0;
    }
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Pack: this platform has no key storage the packer knows.");
        return 1;
    }
    if (CngKey.Exists(keyName))
    {
        Console.Error.WriteLine($"Pack: a key named \"{keyName}\" already exists; `Pack show` prints it.");
        return 1;
    }
    // Non-exportable: the private half never leaves Windows key
    // storage. Signing asks the OS; nothing can copy the key out.
    using var key = CngKey.Create(CngAlgorithm.ECDsaP256, keyName, new CngKeyCreationParameters
    {
        ExportPolicy = CngExportPolicies.None,
        KeyUsage = CngKeyUsages.Signing,
        KeyCreationOptions = CngKeyCreationOptions.None,
    });
    using var ecdsa = new ECDsaCng(key);
    Print(ecdsa, keyName);
    Console.WriteLine();
    Console.WriteLine("Add the base64 line to PackageTrust.CalmComputersKeys in Core/PackageSigning.cs.");
    return 0;
}

static int Show(string keyName)
{
    using var ecdsa = OpenKey(keyName);
    if (ecdsa is null)
    {
        Console.Error.WriteLine($"Pack: no key named \"{keyName}\"; run `Pack keygen` first.");
        return 1;
    }
    Print(ecdsa, keyName);
    return 0;
}

// The machine's signing key by name, or null when there is none.
static ECDsa? OpenKey(string keyName)
{
    if (OperatingSystem.IsMacOS())
    {
        var file = MacKeyFile(keyName);
        if (!File.Exists(file))
            return null;
        var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(file));
        return key;
    }
    return OperatingSystem.IsWindows() && CngKey.Exists(keyName) ? new ECDsaCng(CngKey.Open(keyName)) : null;
}

static void Print(ECDsa ecdsa, string keyName)
{
    var spki = ecdsa.ExportSubjectPublicKeyInfo();
    Console.WriteLine($"Key: {keyName}");
    Console.WriteLine($"Id:  {PackageTrust.KeyId(spki)}");
    Console.WriteLine(Convert.ToBase64String(spki));
}

static int Pack(
    string publishDir, string key, string version, string assembly, string name,
    string description, string publisher, string output, string keyName)
{
    using var ecdsa = OpenKey(keyName);
    if (ecdsa is null)
    {
        Console.Error.WriteLine(
            $"Pack: no signing key named \"{keyName}\" on this machine; run `Pack keygen` first. Nothing was packed.");
        return 1;
    }
    var manifest = new ProgramManifest
    {
        Key = key,
        Version = version,
        Assembly = assembly,
        Name = name,
        Description = description,
        Publisher = publisher,
    };
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
    ProgramPackage.Pack(publishDir, manifest, ecdsa, output);
    Console.WriteLine($"Packed {output} ({manifest.Files.Count} files, key {PackageTrust.KeyId(ecdsa.ExportSubjectPublicKeyInfo())})");
    return 0;
}

// Where a macOS signing key is kept: the user's Application Support,
// under the name, in a folder and file only the user can open.
static string MacKeyFile(string keyName) => Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    "Library", "Application Support", "CalmComputers", "Lightspeed", "signing", keyName + ".pem");
