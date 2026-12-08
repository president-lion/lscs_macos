using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lightspeed.Core;

/// <summary>The detached signature beside a manifest: <c>manifest.sig</c>.
/// Names the algorithm and the signing key so a verifier looks the
/// key up rather than trying every one, and so another algorithm (a
/// hardware-backed key) can join the trusted list later without the
/// format changing.</summary>
public sealed class PackageSignature
{
    public string Algorithm { get; set; } = "";

    /// <summary>See <see cref="PackageTrust.KeyId"/>.</summary>
    public string KeyId { get; set; } = "";

    /// <summary>Base64 of the signature bytes, in the fixed-width
    /// (IEEE P1363) form - no DER, so no encoding ambiguity.</summary>
    public string Signature { get; set; } = "";

    /// <summary>Base64 SubjectPublicKeyInfo of the signing key. Ignored
    /// for a key the shell already holds; for any other it is how the
    /// signature is checked at all, so a package from a key the user
    /// has never seen can still be shown to be intact and offered for
    /// approval. It proves nothing about who holds the key.</summary>
    public string PublicKey { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PackageSignature))]
public sealed partial class PackageSignatureJsonContext : JsonSerializerContext
{
}

/// <summary>A key the user chose to trust, and for which programs. The
/// trust is scoped: the key may sign updates to the programs listed,
/// and nothing else, so trusting someone's timer never lets them ship
/// a replacement editor.</summary>
public sealed class ApprovedKey
{
    /// <summary>See <see cref="PackageTrust.KeyId"/>.</summary>
    public string KeyId { get; set; } = "";

    /// <summary>Base64 SubjectPublicKeyInfo, kept so later packages
    /// are checked against the key that was approved and not against
    /// whatever key they carry.</summary>
    public string PublicKey { get; set; } = "";

    /// <summary>Who the first approved package said it was by. A claim,
    /// kept so the Settings list has a name to read.</summary>
    public string Publisher { get; set; } = "";

    /// <summary>The program keys this key may sign.</summary>
    public List<string> Programs { get; set; } = new();
}

/// <summary>One unsigned package the user chose to install. Nothing
/// identifies its author, so nothing carries over to an update: what
/// is approved is these exact bytes - the manifest's hash, and through
/// its file table every file - and the next version asks again.</summary>
public sealed class ApprovedUnsigned
{
    public string Program { get; set; } = "";
    public string Version { get; set; } = "";
    public string ManifestSha256 { get; set; } = "";
}

/// <summary>The user's own trust decisions: the <c>trust</c> settings
/// document, shell-owned. Edited by the install dialog when the user
/// installs a package that is not CalmComputers', and by Settings'
/// Trusted keys page when they take one back.</summary>
public sealed class TrustApprovals
{
    public const string Key = "trust";

    public List<ApprovedKey> Keys { get; set; } = new();
    public List<ApprovedUnsigned> Unsigned { get; set; } = new();

    public static TrustApprovals From(SettingsService settings) =>
        settings.Get(Key, TrustJsonContext.Default.TrustApprovals);
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(TrustApprovals))]
public sealed partial class TrustJsonContext : JsonSerializerContext
{
}

/// <summary>Where a package's trust comes from, decided by
/// <see cref="PackageTrust.Origin"/>.</summary>
public enum OriginKind
{
    /// <summary>Signed by one of CalmComputers' keys.</summary>
    CalmComputers,

    /// <summary>Signed by a key the user trusted for this program.</summary>
    TrustedByUser,

    /// <summary>Unsigned, and these exact bytes were approved.</summary>
    UnsignedApproved,

    /// <summary>Intact and signed, but by a key not trusted for this
    /// program. Installs only when the user says so.</summary>
    UnknownKey,

    /// <summary>No signature. Installs only when the user says so.</summary>
    Unsigned,
}

/// <summary>A package's standing: the kind, and for a signed one the
/// key. <see cref="ManifestSha256"/> is what an approval of an
/// unsigned package records.</summary>
public sealed record PackageOrigin(
    OriginKind Kind, string? KeyId, byte[]? PublicKey, string ManifestSha256)
{
    /// <summary>Installing this needs the user's word, and loading it
    /// without that word is a refusal.</summary>
    public bool NeedsApproval => Kind is OriginKind.UnknownKey or OriginKind.Unsigned;

    /// <summary>What a refusal says when the user's word is missing.</summary>
    public string Refusal => Kind switch
    {
        OriginKind.Unsigned => $"unsigned (no {ProgramPackage.SignatureFileName})",
        OriginKind.UnknownKey => $"signed by an untrusted key ({KeyId})",
        _ => "",
    };
}

/// <summary>
/// The public keys a shell accepts packages from. A package is
/// CalmComputers' because its manifest is signed by one of these; the
/// private halves live in Windows key storage on the signing
/// machines, non-exportable, and never in this repository. Rotation
/// is adding a key here and shipping a shell; revocation is the
/// reverse. Tests build their own trust over an ephemeral key, so the
/// suite never touches a real one.
/// </summary>
public sealed class PackageTrust
{
    /// <summary>ECDSA over NIST P-256 with SHA-256: in the BCL, and the
    /// one algorithm Windows key storage can hold non-exportably.</summary>
    public const string EcdsaP256Sha256 = "ecdsa-p256-sha256";

    /// <summary>CalmComputers' signing keys, as base64
    /// SubjectPublicKeyInfo. Add the line <c>Pack keygen</c> prints.</summary>
    public static readonly string[] CalmComputersKeys =
    {
        // fbf2eef1ccc13f44, workstation key
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEpkVKAL+rmLrXaE+l0UVzAwrOt5vuQ4iSzSj+jouej1pfWMs9nYpZSponP3xD3lV2BWppojQatnQw2J3m2JJLNw==",
        // 21cf4e9dbb325664, laptop key
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEMTXHKscvRKgEyaeHWWtelNRnr/gfsJDYQeqAsKoeqbCyry0gnOvNQc0xtDLNryG11O7oZ80xkHBil4Qv2ojtgQ==",
        // 9b02431d8c373db9, president-lion's Mac (this fork's builds)
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEC6uCUo6+ZgOcJiCF2BESOR8t/hA5uw9PwqE8vlxNxWqDpTkiWrD59UUN+3Bik5OUnbl3ZYkB1joDMEhmgrw49A==",
};

    /// <summary>The shell's trust: CalmComputers' keys.</summary>
    public static PackageTrust Default { get; } = FromPublicKeys(
        CalmComputersKeys.Select(Convert.FromBase64String).ToArray());

    private readonly Dictionary<string, byte[]> _keys;
    private readonly Action? _save;

    private PackageTrust(Dictionary<string, byte[]> keys, TrustApprovals approvals, Action? save)
    {
        _keys = keys;
        Approvals = approvals;
        _save = save;
    }

    /// <summary>The user's approvals. In memory only unless the trust
    /// came from <see cref="WithApprovals"/>.</summary>
    public TrustApprovals Approvals { get; }

    /// <summary>The same keys over the user's approvals - the shell's
    /// <c>trust</c> document - with <paramref name="save"/> run after
    /// every change. An approval is saved at once rather than on the
    /// shell's next flush: a program installed on it and then a crash
    /// before the flush would be refused at the next start.</summary>
    public PackageTrust WithApprovals(TrustApprovals approvals, Action? save = null) =>
        new(_keys, approvals, save);

    /// <summary>Persist the approvals; for an editor of them.</summary>
    public void Save() => _save?.Invoke();

    /// <summary>Trust exactly these keys (SubjectPublicKeyInfo DER).</summary>
    public static PackageTrust FromPublicKeys(params byte[][] publicKeys)
    {
        var trust = new PackageTrust(
            new Dictionary<string, byte[]>(StringComparer.Ordinal), new TrustApprovals(), save: null);
        foreach (var key in publicKeys)
        {
            using var check = ECDsa.Create();
            check.ImportSubjectPublicKeyInfo(key, out _);
            trust._keys[KeyId(key)] = key;
        }
        return trust;
    }

    public IReadOnlyCollection<string> KeyIds => _keys.Keys;

    /// <summary>A key's short name: the first sixteen hex digits of the
    /// SHA-256 of its SubjectPublicKeyInfo. Carried in every signature
    /// and printed by keygen, so a refusal can name the key it did not
    /// recognise.</summary>
    public static string KeyId(byte[] subjectPublicKeyInfo) =>
        Convert.ToHexStringLower(SHA256.HashData(subjectPublicKeyInfo))[..16];

    /// <summary>Decide a package's standing from its manifest bytes,
    /// the program key the manifest names, and its signature, or null
    /// when there is none. Throws <see cref="InvalidDataException"/>
    /// for a signature that is present and wrong - an unknown
    /// algorithm, bytes that do not verify, a key that is not the one
    /// it names - because that is damage or tampering, which no
    /// approval may wave through. Everything else is an answer, and
    /// <see cref="PackageOrigin.NeedsApproval"/> says whether the user
    /// must be asked.</summary>
    public PackageOrigin Origin(
        ReadOnlySpan<byte> manifestBytes, string programKey, PackageSignature? signature)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
        if (signature is null)
        {
            var approved = Approvals.Unsigned.Any(u =>
                string.Equals(u.Program, programKey, StringComparison.OrdinalIgnoreCase)
                && u.ManifestSha256 == digest);
            return new PackageOrigin(
                approved ? OriginKind.UnsignedApproved : OriginKind.Unsigned, null, null, digest);
        }
        if (signature.Algorithm != EcdsaP256Sha256)
            throw new InvalidDataException($"signed with an unknown algorithm ({signature.Algorithm})");
        var bytes = Base64(signature.Signature, "the signature is not readable");

        if (_keys.TryGetValue(signature.KeyId, out var ours))
        {
            Check(ours, manifestBytes, bytes);
            return new PackageOrigin(OriginKind.CalmComputers, signature.KeyId, ours, digest);
        }

        // Not ours. A key the user approved is checked against what
        // was approved; any other only against the key the package
        // carries, which shows the package is intact and nothing about
        // who made it.
        var stored = Approvals.Keys.FirstOrDefault(k => k.KeyId == signature.KeyId);
        var key = stored is not null
            ? Base64(stored.PublicKey, "an approved key is not readable")
            : signature.PublicKey.Length > 0
                ? Base64(signature.PublicKey, "the signing key is not readable")
                : throw new InvalidDataException($"signed by an untrusted key ({signature.KeyId})");
        if (KeyId(key) != signature.KeyId)
            throw new InvalidDataException("the signature names a different key from the one it carries");
        Check(key, manifestBytes, bytes);
        var trusted = stored is not null
            && stored.Programs.Contains(programKey, StringComparer.OrdinalIgnoreCase);
        return new PackageOrigin(
            trusted ? OriginKind.TrustedByUser : OriginKind.UnknownKey, signature.KeyId, key, digest);
    }

    /// <summary>The key the user trusted for <paramref name="programKey"/>,
    /// if any - so the install dialog can say when a package is signed
    /// by a different one.</summary>
    public ApprovedKey? ApprovedFor(string programKey) =>
        Approvals.Keys.FirstOrDefault(k =>
            k.Programs.Contains(programKey, StringComparer.OrdinalIgnoreCase));

    /// <summary>Record the user's word for a package that needed it,
    /// and save. A key approved for a program takes the program from
    /// any key that had it before: the pin moves, it is not shared.
    /// Unsigned approvals accumulate, one per set of bytes, so a
    /// rollback install stays loadable.</summary>
    public void Approve(ProgramManifest manifest, PackageOrigin origin)
    {
        switch (origin.Kind)
        {
            case OriginKind.Unsigned:
                Approvals.Unsigned.Add(new ApprovedUnsigned
                {
                    Program = manifest.Key, Version = manifest.Version,
                    ManifestSha256 = origin.ManifestSha256,
                });
                break;
            case OriginKind.UnknownKey:
                foreach (var other in Approvals.Keys)
                    other.Programs.RemoveAll(p => string.Equals(p, manifest.Key, StringComparison.OrdinalIgnoreCase));
                Approvals.Keys.RemoveAll(k => k.Programs.Count == 0 && k.KeyId != origin.KeyId);
                var entry = Approvals.Keys.FirstOrDefault(k => k.KeyId == origin.KeyId);
                if (entry is null)
                {
                    entry = new ApprovedKey
                    {
                        KeyId = origin.KeyId!,
                        PublicKey = Convert.ToBase64String(origin.PublicKey!),
                        Publisher = manifest.Publisher,
                    };
                    Approvals.Keys.Add(entry);
                }
                entry.Programs.Add(manifest.Key);
                break;
            default:
                return;
        }
        Save();
    }

    private static byte[] Base64(string text, string failure)
    {
        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            throw new InvalidDataException(failure);
        }
    }

    private static void Check(byte[] publicKey, ReadOnlySpan<byte> manifestBytes, byte[] signature)
    {
        using var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportSubjectPublicKeyInfo(publicKey, out _);
        }
        catch (CryptographicException)
        {
            throw new InvalidDataException("the signing key is not readable");
        }
        if (!ecdsa.VerifyData(
                manifestBytes, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("the signature does not match the manifest");
    }

    /// <summary>Sign manifest bytes with a private key - the packer's
    /// half. The key is whatever <see cref="ECDsa"/> the caller holds:
    /// an ephemeral one in tests, a Windows key-storage handle in the
    /// signing tool.</summary>
    public static PackageSignature Sign(ECDsa privateKey, ReadOnlySpan<byte> manifestBytes)
    {
        var signature = privateKey.SignData(
            manifestBytes, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var publicKey = privateKey.ExportSubjectPublicKeyInfo();
        return new PackageSignature
        {
            Algorithm = EcdsaP256Sha256,
            KeyId = KeyId(publicKey),
            Signature = Convert.ToBase64String(signature),
            PublicKey = Convert.ToBase64String(publicKey),
        };
    }

    public static byte[] Serialize(PackageSignature signature) =>
        JsonSerializer.SerializeToUtf8Bytes(
            signature, PackageSignatureJsonContext.Default.PackageSignature);

    /// <summary>Throws <see cref="InvalidDataException"/> for bytes
    /// that are not a signature file.</summary>
    public static PackageSignature Deserialize(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return JsonSerializer.Deserialize(
                    bytes, PackageSignatureJsonContext.Default.PackageSignature)
                ?? throw new InvalidDataException("the signature file is empty");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"the signature file is not valid: {e.Message}");
        }
    }
}
