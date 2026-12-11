using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PokeQuad.Models;

namespace PokeQuad.Services.Updates;

/// <summary>Release notes carried inside the signed manifest (the GitHub release body is never trusted).</summary>
public sealed record UpdateNotes(string English, string Portuguese);

/// <summary>A manifest whose ECDSA signature was verified against an embedded trusted key.</summary>
public sealed record VerifiedUpdateManifest(
    SemanticVersion Version,
    string Tag,
    string Repository,
    string InstallerName,
    long InstallerSize,
    byte[] InstallerSha256,
    DateTimeOffset ReleasedAt,
    UpdateNotes Notes,
    string KeyId)
{
    public string InstallerSha256Hex => Convert.ToHexString(InstallerSha256).ToLowerInvariant();
}

public sealed class UpdateVerificationException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// The DRIFTR signed update manifest (format 1).
///
/// Integrity and publisher authenticity come from an ECDSA P-256 / SHA-256 signature made offline with a private key
/// that never leaves the owner's signing store; DRIFTR embeds only the public keys (<see cref="UpdateTrust"/>). This
/// is not Authenticode: Windows still treats the installer as unsigned, so SmartScreen and UAC behave as for any
/// downloaded file. The signature binds the installer's exact name, size and SHA-256, so a download that differs in
/// any byte is rejected before it can run.
///
/// Outer document: <c>{"format":"driftr-update-manifest","format_version":1,"key_id":"…","payload":"base64","signature":"base64"}</c>.
/// The signature (IEEE P1363, 64 bytes) covers <see cref="SignatureContext"/> followed by the decoded payload bytes,
/// so the signed bytes are exactly what is parsed (no JSON canonicalization) and cannot be reused in another context.
/// </summary>
public static class UpdateManifest
{
    public const string Format = "driftr-update-manifest";
    public const int FormatVersion = 1;
    public const string AssetName = "driftr-update-manifest.json";
    public const string Product = "DRIFTR";
    public const string Channel = "stable";
    public const int MaxDocumentBytes = 64 * 1024;
    public const int MaxNotesLength = 4000;
    public const long MaxInstallerBytes = 200L * 1024 * 1024;
    public static ReadOnlySpan<byte> SignatureContext => "DRIFTR-UPDATE-MANIFEST-V1\n"u8;

    public static string InstallerNameFor(SemanticVersion version) => $"DRIFTR-Setup-{version}.exe";

    public static byte[] SignedBytes(ReadOnlySpan<byte> payload)
    {
        byte[] data = new byte[SignatureContext.Length + payload.Length];
        SignatureContext.CopyTo(data);
        payload.CopyTo(data.AsSpan(SignatureContext.Length));
        return data;
    }

    /// <summary>Verifies the signature with one of <paramref name="trustedKeys"/> (key id → SubjectPublicKeyInfo DER), then the payload rules.</summary>
    public static VerifiedUpdateManifest Verify(ReadOnlySpan<byte> document, IReadOnlyDictionary<string, byte[]> trustedKeys,
        string expectedRepository)
    {
        if (document.Length is 0 or > MaxDocumentBytes) throw new UpdateVerificationException("manifest-size");
        string keyId;
        byte[] payload, signature;
        try
        {
            using JsonDocument outer = JsonDocument.Parse(document.ToArray(), StrictOptions);
            JsonElement root = RequireObject(outer.RootElement, ["format", "format_version", "key_id", "payload", "signature"]);
            if (RequireString(root, "format") != Format || !root.GetProperty("format_version").TryGetInt32(out int version) ||
                version != FormatVersion) throw new UpdateVerificationException("manifest-format");
            keyId = RequireString(root, "key_id");
            payload = Convert.FromBase64String(RequireString(root, "payload"));
            signature = Convert.FromBase64String(RequireString(root, "signature"));
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            throw new UpdateVerificationException("manifest-malformed");
        }

        if (!trustedKeys.TryGetValue(keyId, out byte[]? publicKey)) throw new UpdateVerificationException("manifest-untrusted-key");
        if (signature.Length != 64 || payload.Length == 0) throw new UpdateVerificationException("manifest-signature");
        using (ECDsa ecdsa = ECDsa.Create())
        {
            try { ecdsa.ImportSubjectPublicKeyInfo(publicKey, out _); }
            catch (CryptographicException) { throw new UpdateVerificationException("manifest-untrusted-key"); }
            if (ecdsa.KeySize != 256 ||
                !ecdsa.VerifyData(SignedBytes(payload), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new UpdateVerificationException("manifest-signature");
        }
        return ParsePayload(payload, keyId, expectedRepository);
    }

    private static VerifiedUpdateManifest ParsePayload(byte[] payload, string keyId, string expectedRepository)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload, StrictOptions);
            JsonElement root = RequireObject(document.RootElement,
                ["product", "channel", "repository", "version", "tag", "released_at", "installer", "notes"]);
            if (RequireString(root, "product") != Product) throw new UpdateVerificationException("manifest-product");
            if (RequireString(root, "channel") != Channel) throw new UpdateVerificationException("manifest-channel");
            string repository = RequireString(root, "repository");
            if (!string.Equals(repository, expectedRepository, StringComparison.Ordinal)) throw new UpdateVerificationException("manifest-repository");
            if (!SemanticVersion.TryParse(RequireString(root, "version"), out SemanticVersion? version) || version!.IsPrerelease ||
                version.ToString() != RequireString(root, "version")) throw new UpdateVerificationException("manifest-version");
            string tag = RequireString(root, "tag");
            if (tag != $"v{version}") throw new UpdateVerificationException("manifest-tag");
            if (!DateTimeOffset.TryParseExact(RequireString(root, "released_at"), "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset releasedAt))
                throw new UpdateVerificationException("manifest-date");

            JsonElement installer = RequireObject(root.GetProperty("installer"), ["name", "size", "sha256"]);
            string name = RequireString(installer, "name");
            if (name != InstallerNameFor(version)) throw new UpdateVerificationException("manifest-installer-name");
            if (!installer.GetProperty("size").TryGetInt64(out long size) || size <= 0 || size > MaxInstallerBytes)
                throw new UpdateVerificationException("manifest-installer-size");
            string hex = RequireString(installer, "sha256");
            if (hex.Length != 64 || hex.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                throw new UpdateVerificationException("manifest-installer-hash");

            JsonElement notes = RequireObject(root.GetProperty("notes"), ["en", "pt-BR"]);
            var parsedNotes = new UpdateNotes(CleanNotes(RequireString(notes, "en")), CleanNotes(RequireString(notes, "pt-BR")));
            return new VerifiedUpdateManifest(version, tag, repository, name, size, Convert.FromHexString(hex), releasedAt, parsedNotes, keyId);
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            throw new UpdateVerificationException("manifest-malformed");
        }
    }

    private static readonly JsonDocumentOptions StrictOptions = new() { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 8 };

    // Exactly the expected properties, each once: a signed document with extra or duplicated fields is not format 1.
    private static JsonElement RequireObject(JsonElement element, string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new UpdateVerificationException("manifest-malformed");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
            if (!names.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw new UpdateVerificationException("manifest-malformed");
        if (seen.Count != names.Length) throw new UpdateVerificationException("manifest-malformed");
        return element;
    }

    private static string RequireString(JsonElement element, string name)
    {
        JsonElement value = element.GetProperty(name);
        if (value.ValueKind != JsonValueKind.String) throw new UpdateVerificationException("manifest-malformed");
        return value.GetString()!;
    }

    private static string CleanNotes(string value)
    {
        string normalized = value.Replace("\r\n", "\n").Trim();
        if (normalized.Length > MaxNotesLength || normalized.Any(c => char.IsControl(c) && c != '\n'))
            throw new UpdateVerificationException("manifest-notes");
        return normalized;
    }

    /// <summary>Builds and signs a format-1 manifest. Used only by the offline signing tool and the tests.</summary>
    public static byte[] CreateSigned(ECDsa signingKey, string keyId, string repository, SemanticVersion version, long installerSize,
        byte[] installerSha256, DateTimeOffset releasedAt, UpdateNotes notes)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["product"] = Product,
            ["channel"] = Channel,
            ["repository"] = repository,
            ["version"] = version.ToString(),
            ["tag"] = $"v{version}",
            ["released_at"] = releasedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["installer"] = new Dictionary<string, object>
            {
                ["name"] = InstallerNameFor(version),
                ["size"] = installerSize,
                ["sha256"] = Convert.ToHexString(installerSha256).ToLowerInvariant(),
            },
            ["notes"] = new Dictionary<string, string> { ["en"] = notes.English, ["pt-BR"] = notes.Portuguese },
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        byte[] signature = signingKey.SignData(SignedBytes(payload), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["format"] = Format,
            ["format_version"] = FormatVersion,
            ["key_id"] = keyId,
            ["payload"] = Convert.ToBase64String(payload),
            ["signature"] = Convert.ToBase64String(signature),
        }, new JsonSerializerOptions { WriteIndented = true });
    }
}
