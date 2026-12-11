// DRIFTR update manifest signing tool (offline, owner-operated).
//
//   new-key        --store <dir> --id <key-id>
//   public-key     --store <dir> --id <key-id>
//   export-backup  --store <dir> --id <key-id> --out <file.pem>      (asks for a passphrase twice)
//   import-backup  --store <dir> --id <key-id> --in <file.pem>       (asks for the passphrase)
//   sign           --store <dir> --id <key-id> --installer <exe> --version <x.y.z>
//                  --notes-en <file> --notes-pt <file> --out <manifest.json> [--released-at <yyyy-MM-ddTHH:mm:ssZ>]
//   verify         --manifest <file> --public-key <base64> --id <key-id> [--installer <exe>]
//
// Private keys are stored only as DPAPI (CurrentUser) blobs in --store, which must be outside every Git working tree.
// Nothing here prints, logs or writes a private key in clear text. Backups are passphrase-encrypted PKCS#8.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PokeQuad.Models;
using PokeQuad.Services.Updates;

const string Repository = "aliriojunior/DRIFTR";

try
{
    if (args.Length == 0) return Usage();
    var options = ParseOptions(args.Skip(1).ToArray());
    switch (args[0])
    {
        case "new-key": return NewKey(Store(options), KeyId(options));
        case "public-key": Console.WriteLine(PublicKey(Store(options), KeyId(options))); return 0;
        case "export-backup": return ExportBackup(Store(options), KeyId(options), Required(options, "out"));
        case "import-backup": return ImportBackup(Store(options), KeyId(options), Required(options, "in"));
        case "sign": return Sign(options);
        case "verify": return Verify(options);
        default: return Usage();
    }
}
catch (Exception error) when (error is ArgumentException or IOException or CryptographicException or UpdateVerificationException or InvalidOperationException)
{
    Console.Error.WriteLine($"error: {error.Message}");
    return 1;
}

static int Usage()
{
    Console.Error.WriteLine("usage: driftr-update-signing new-key|public-key|export-backup|import-backup|sign|verify [options]  (see Program.cs)");
    return 2;
}

static Dictionary<string, string> ParseOptions(string[] args)
{
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    for (int i = 0; i < args.Length; i += 2)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length) throw new ArgumentException($"bad option {args[i]}");
        result[args[i][2..]] = args[i + 1];
    }
    return result;
}

static string Required(Dictionary<string, string> options, string name) =>
    options.TryGetValue(name, out string? value) && !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException($"--{name} is required");

static string KeyId(Dictionary<string, string> options)
{
    string id = Required(options, "id");
    if (id.Length is < 8 or > 48 || !id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
        throw new ArgumentException("--id must be 8-48 characters: a-z, 0-9, '-'");
    return id;
}

static string Store(Dictionary<string, string> options)
{
    string store = Path.GetFullPath(Required(options, "store"));
    RejectInsideRepository(store);
    Directory.CreateDirectory(store);
    return store;
}

static void RejectInsideRepository(string path)
{
    for (DirectoryInfo? directory = new(Path.GetFullPath(path)); directory is not null; directory = directory.Parent)
    {
        if (Directory.Exists(Path.Combine(directory.FullName, ".git")) || File.Exists(Path.Combine(directory.FullName, ".git")))
            throw new InvalidOperationException($"refusing to use a location inside a Git working tree: {directory.FullName}");
    }
}

static byte[] Entropy(string id) => Encoding.UTF8.GetBytes($"DRIFTR update signing key v1:{id}");
static string KeyPath(string store, string id) => Path.Combine(store, $"{id}.p8.dpapi");
static string PublicPath(string store, string id) => Path.Combine(store, $"{id}.pub");

static int NewKey(string store, string id)
{
    if (File.Exists(KeyPath(store, id))) throw new InvalidOperationException($"key {id} already exists; keys are never overwritten");
    using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    SaveKey(store, id, key);
    Console.WriteLine($"created {id}; public key (embed in UpdateTrust.cs):");
    Console.WriteLine(PublicKey(store, id));
    return 0;
}

static void SaveKey(string store, string id, ECDsa key)
{
    byte[] pkcs8 = key.ExportPkcs8PrivateKey();
    try
    {
        byte[] protectedKey = System.Security.Cryptography.ProtectedData.Protect(pkcs8, Entropy(id), DataProtectionScope.CurrentUser);
        using (var stream = new FileStream(KeyPath(store, id), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write(protectedKey);
        File.WriteAllText(PublicPath(store, id), Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) + Environment.NewLine);
    }
    finally
    {
        CryptographicOperations.ZeroMemory(pkcs8);
    }
}

static ECDsa LoadKey(string store, string id)
{
    byte[] pkcs8 = System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(KeyPath(store, id)), Entropy(id), DataProtectionScope.CurrentUser);
    try
    {
        ECDsa key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8, out _);
        if (key.KeySize != 256) throw new CryptographicException("not a P-256 key");
        return key;
    }
    finally
    {
        CryptographicOperations.ZeroMemory(pkcs8);
    }
}

static string PublicKey(string store, string id)
{
    using ECDsa key = LoadKey(store, id);
    string fromKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    if (File.Exists(PublicPath(store, id)) && File.ReadAllText(PublicPath(store, id)).Trim() != fromKey)
        throw new CryptographicException("the stored public key does not match the private key");
    return fromKey;
}

static string ReadPassphrase(string prompt)
{
    if (Console.IsInputRedirected) throw new InvalidOperationException("the passphrase must be typed interactively");
    Console.Error.Write(prompt);
    var builder = new StringBuilder();
    while (true)
    {
        ConsoleKeyInfo key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace) { if (builder.Length > 0) builder.Length--; continue; }
        if (!char.IsControl(key.KeyChar)) builder.Append(key.KeyChar);
    }
    Console.Error.WriteLine();
    return builder.ToString();
}

static int ExportBackup(string store, string id, string output)
{
    output = Path.GetFullPath(output);
    RejectInsideRepository(output);
    string first = ReadPassphrase("Backup passphrase (at least 16 characters): ");
    if (first.Length < 16) throw new ArgumentException("the passphrase must have at least 16 characters");
    if (ReadPassphrase("Repeat the passphrase: ") != first) throw new ArgumentException("the passphrases differ");
    using ECDsa key = LoadKey(store, id);
    string pem = key.ExportEncryptedPkcs8PrivateKeyPem(first,
        new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1_000_000));
    using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        writer.Write($"# DRIFTR update signing key {id} (encrypted PKCS#8, AES-256, PBKDF2-SHA256)\n{pem}\n");
    Console.WriteLine($"wrote encrypted backup of {id} to {output}");
    return 0;
}

static int ImportBackup(string store, string id, string input)
{
    if (File.Exists(KeyPath(store, id))) throw new InvalidOperationException($"key {id} already exists in this store");
    string text = File.ReadAllText(input);
    int start = text.IndexOf("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal);
    if (start < 0) throw new ArgumentException("not an encrypted PKCS#8 backup");
    using ECDsa key = ECDsa.Create();
    key.ImportFromEncryptedPem(text[start..], ReadPassphrase("Backup passphrase: "));
    if (key.KeySize != 256) throw new CryptographicException("not a P-256 key");
    SaveKey(store, id, key);
    Console.WriteLine($"imported {id}; public key: {Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())}");
    return 0;
}

static int Sign(Dictionary<string, string> options)
{
    string store = Store(options);
    string id = KeyId(options);
    if (!SemanticVersion.TryParse(Required(options, "version"), out SemanticVersion? version) || version!.IsPrerelease)
        throw new ArgumentException("--version must be a stable x.y.z version");
    string installer = Path.GetFullPath(Required(options, "installer"));
    if (Path.GetFileName(installer) != UpdateManifest.InstallerNameFor(version))
        throw new ArgumentException($"the installer must be named {UpdateManifest.InstallerNameFor(version)}");
    var notes = new UpdateNotes(File.ReadAllText(Required(options, "notes-en")).Trim(), File.ReadAllText(Required(options, "notes-pt")).Trim());
    DateTimeOffset releasedAt = options.TryGetValue("released-at", out string? when)
        ? DateTimeOffset.ParseExact(when, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
        : DateTimeOffset.UtcNow;
    byte[] sha256;
    long size;
    using (FileStream stream = File.OpenRead(installer))
    {
        size = stream.Length;
        sha256 = SHA256.HashData(stream);
    }
    string output = Path.GetFullPath(Required(options, "out"));
    byte[] manifest;
    string publicKey;
    using (ECDsa key = LoadKey(store, id))
    {
        manifest = UpdateManifest.CreateSigned(key, id, Repository, version, size, sha256, releasedAt, notes);
        publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }
    VerifiedUpdateManifest verified = UpdateManifest.Verify(manifest,
        new Dictionary<string, byte[]> { [id] = Convert.FromBase64String(publicKey) }, Repository);
    File.WriteAllBytes(output, manifest);
    Console.WriteLine($"signed {verified.InstallerName} ({verified.InstallerSize} bytes, SHA-256 {verified.InstallerSha256Hex}) with {id}");
    Console.WriteLine($"wrote {output}");
    return 0;
}

static int Verify(Dictionary<string, string> options)
{
    string id = KeyId(options);
    byte[] document = File.ReadAllBytes(Required(options, "manifest"));
    VerifiedUpdateManifest manifest = UpdateManifest.Verify(document,
        new Dictionary<string, byte[]> { [id] = Convert.FromBase64String(Required(options, "public-key")) }, Repository);
    Console.WriteLine($"signature OK ({manifest.KeyId}): DRIFTR {manifest.Version}, {manifest.InstallerName}, {manifest.InstallerSize} bytes, SHA-256 {manifest.InstallerSha256Hex}");
    if (options.TryGetValue("installer", out string? installer))
    {
        using FileStream stream = File.OpenRead(installer);
        bool match = stream.Length == manifest.InstallerSize &&
                     CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), manifest.InstallerSha256) &&
                     Path.GetFileName(installer) == manifest.InstallerName;
        Console.WriteLine(match ? "installer matches the manifest" : "INSTALLER DOES NOT MATCH THE MANIFEST");
        return match ? 0 : 1;
    }
    return 0;
}
