using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PokeQuad.Config;
using PokeQuad.Models;
using PokeQuad.Presentation;
using PokeQuad.Services;
using PokeQuad.Services.Updates;

/// <summary>
/// DRIFTR 2.2.0 in-app updater. Every network exchange is an in-process fake (or loopback), every key is a throwaway
/// generated here, and every file lives under the test's temporary root. Nothing is installed or executed.
/// </summary>
static class UpdaterTests
{
    const string Repo = "aliriojunior/DRIFTR";
    const string KeyId = "test-key-0001";

    public static async Task RunAsync(string root)
    {
        TestReleaseKeys();
        TestManifestVerification();
        TestAssetSelection();
        TestTransportPolicy();
        await TestOfferPreparationAsync(Path.Combine(root, "offer"));
        await TestDownloaderAsync(Path.Combine(root, "download"));
        TestFolderSafety(Path.Combine(root, "folder"));
        TestPendingUpdates(Path.Combine(root, "pending"));
        TestInstallLocationAndLauncher();
        TestNotificationRules();
        TestInstallerDefinition();
        TestUpdateText();
    }

    // ------------------------------------------------------------------ fixtures

    static SemanticVersion V(string value) => SemanticVersion.TryParse(value, out SemanticVersion? parsed) ? parsed! : throw new ArgumentException(value);

    static (ECDsa Key, Dictionary<string, byte[]> Trusted) NewKey(string id = KeyId)
    {
        ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key, new Dictionary<string, byte[]> { [id] = key.ExportSubjectPublicKeyInfo() });
    }

    static readonly UpdateNotes Notes = new("Synthetic notes.\nSecond line.", "Notas sintéticas.\nSegunda linha.");

    static byte[] Installer(int size = 4096, byte seed = 7) => Enumerable.Range(0, size).Select(i => (byte)(i * 31 + seed)).ToArray();

    static byte[] Signed(ECDsa key, string version, byte[] installer, string repository = Repo, string id = KeyId) =>
        UpdateManifest.CreateSigned(key, id, repository, V(version), installer.Length, SHA256.HashData(installer),
            new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero), Notes);

    /// <summary>Signs an arbitrary payload exactly as the tool does, to test the payload rules behind a valid signature.</summary>
    static byte[] SignRaw(ECDsa key, string payload, string id = KeyId, bool withContext = true)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        byte[] signature = key.SignData(withContext ? UpdateManifest.SignedBytes(bytes) : bytes, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["format"] = UpdateManifest.Format, ["format_version"] = 1, ["key_id"] = id,
            ["payload"] = Convert.ToBase64String(bytes), ["signature"] = Convert.ToBase64String(signature),
        });
    }

    static string Payload(string version = "2.3.0", string? name = null, long size = 4096, string? sha = null, string extra = "",
        string repository = Repo, string channel = "stable", string notesEn = "n") =>
        "{\"product\":\"DRIFTR\",\"channel\":\"" + channel + "\",\"repository\":\"" + repository + "\",\"version\":\"" + version + "\",\"tag\":\"v" + version +
        "\",\"released_at\":\"2026-12-11T12:00:00Z\",\"installer\":{\"name\":\"" + (name ?? $"DRIFTR-Setup-{version}.exe") + "\",\"size\":" + size +
        ",\"sha256\":\"" + (sha ?? new string('a', 64)) + "\"},\"notes\":{\"en\":" + JsonSerializer.Serialize(notesEn) + ",\"pt-BR\":\"p\"}" + extra + "}";

    static string Rejection(Action action)
    {
        try { action(); return "accepted"; }
        catch (UpdateVerificationException error) { return error.Reason; }
    }

    static async Task<string> DownloadRejection(Func<Task> action)
    {
        try { await action(); return "accepted"; }
        catch (UpdateDownloadException error) { return error.Reason; }
    }

    static Uri Asset(string tag, string name) => UpdateEndpoint.Production.ExpectedAssetUri(tag, name);

    static AvailableUpdate Release(string version, byte[] installer, byte[] manifest, IEnumerable<ReleaseAsset>? extra = null)
    {
        string tag = $"v{version}";
        var assets = new List<ReleaseAsset>
        {
            new($"DRIFTR-Setup-{version}.exe", installer.Length, Asset(tag, $"DRIFTR-Setup-{version}.exe"), "uploaded"),
            new(UpdateManifest.AssetName, manifest.Length, Asset(tag, UpdateManifest.AssetName), "uploaded"),
        };
        if (extra is not null) assets.AddRange(extra);
        return new AvailableUpdate(V(version), new Uri($"https://github.com/{Repo}/releases/tag/{tag}"), tag, assets);
    }

    static HttpResponseMessage Bytes(byte[] body, HttpStatusCode status = HttpStatusCode.OK, bool contentLength = true)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(body) };
        if (!contentLength) response.Content = new StreamContent(new MemoryStream(body));
        return response;
    }

    static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return responder(request, cancellationToken);
        }
    }

    /// <summary>A body that delivers some bytes and then never completes (a stalled connection).</summary>
    sealed class StallingStream(byte[] first) : Stream
    {
        private bool _sent;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent) { _sent = true; first.CopyTo(buffer); return first.Length; }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ------------------------------------------------------------------ tests

    static void TestReleaseKeys()
    {
        Assert(UpdateTrust.ReleaseKeySet.Count == 2 && UpdateTrust.ReleaseKeySet.Values.All(spki =>
        {
            using ECDsa key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out int read);
            return read == spki.Length && key.KeySize == 256;
        }), "The embedded release keys are two P-256 public keys (signing key and offline recovery key).");
        string source = File.ReadAllText(Path.Combine(RepositoryRoot(), "Services", "Updates", "UpdateTrust.cs"));
        Assert(!source.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase) && !source.Contains("MIG", StringComparison.Ordinal),
            "Only SubjectPublicKeyInfo values (no PKCS#8 private key material) are embedded in the source.");
        Assert(UpdateTrust.Current.Keys.SequenceEqual(UpdateTrust.ReleaseKeySet.Keys),
            "Without the isolated harness variable, a test build trusts exactly the release keys.");
    }

    static void TestManifestVerification()
    {
        (ECDsa key, Dictionary<string, byte[]> trusted) = NewKey();
        byte[] installer = Installer();
        byte[] document = Signed(key, "2.3.0", installer);
        VerifiedUpdateManifest manifest = UpdateManifest.Verify(document, trusted, Repo);
        Assert(manifest.Version.ToString() == "2.3.0" && manifest.Tag == "v2.3.0" && manifest.InstallerName == "DRIFTR-Setup-2.3.0.exe" &&
               manifest.InstallerSize == installer.Length && manifest.InstallerSha256.SequenceEqual(SHA256.HashData(installer)) &&
               manifest.Notes == Notes && manifest.KeyId == KeyId,
            "A manifest signed by a trusted key verifies and binds version, tag, installer name, size, SHA-256 and notes.");

        // Any change to the signed payload breaks the signature.
        using (JsonDocument outer = JsonDocument.Parse(document))
        {
            byte[] payload = Convert.FromBase64String(outer.RootElement.GetProperty("payload").GetString()!);
            string text = Encoding.UTF8.GetString(payload).Replace("\"size\": 4096", "\"size\": 4097");
            Assert(text != Encoding.UTF8.GetString(payload), "fixture edits the size");
            byte[] forged = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                ["format"] = UpdateManifest.Format, ["format_version"] = 1, ["key_id"] = KeyId,
                ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), ["signature"] = outer.RootElement.GetProperty("signature").GetString()!,
            });
            Assert(Rejection(() => UpdateManifest.Verify(forged, trusted, Repo)) == "manifest-signature",
                "A manifest whose payload was altered after signing (larger installer size) is rejected.");
        }
        (ECDsa other, Dictionary<string, byte[]> otherTrusted) = NewKey();
        Assert(Rejection(() => UpdateManifest.Verify(Signed(other, "2.3.0", installer), trusted, Repo)) == "manifest-signature",
            "A manifest signed by an untrusted key under a trusted key id is rejected.");
        Assert(Rejection(() => UpdateManifest.Verify(Signed(key, "2.3.0", installer, id: "unknown-key-01"), trusted, Repo)) == "manifest-untrusted-key",
            "A manifest naming an unknown key id is rejected.");
        Assert(Rejection(() => UpdateManifest.Verify(Signed(key, "2.3.0", installer), otherTrusted, Repo)) == "manifest-signature",
            "A genuine manifest is rejected when its key is not the one trusted for that id.");
        Assert(Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload(), withContext: false), trusted, Repo)) == "manifest-signature",
            "A signature made without the DRIFTR manifest context string is rejected (no cross-protocol reuse).");
        Assert(Rejection(() => UpdateManifest.Verify(Signed(key, "2.3.0", installer, repository: "someone/DRIFTR"), trusted, Repo)) == "manifest-repository",
            "A manifest for another repository is rejected.");
        Assert(Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload("2.3.0-rc.1")), trusted, Repo)) == "manifest-version",
            "A prerelease manifest is rejected even when correctly signed.");
        Assert(Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload(channel: "beta")), trusted, Repo)) == "manifest-channel",
            "A manifest for another channel is rejected.");
        foreach (string name in new[] { @"..\DRIFTR-Setup-2.3.0.exe", "DRIFTR-Setup-2.3.0.exe:x", "DRIFTR-Setup-2.2.0.exe", "setup.exe", "DRIFTR-Setup-2.3.0.msi" })
            Assert(Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload(name: name.Replace(@"\", @"\\"))), trusted, Repo)) == "manifest-installer-name",
                $"A signed manifest with the unexpected installer name {name} is rejected.");
        Assert(Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload(size: UpdateManifest.MaxInstallerBytes + 1)), trusted, Repo)) == "manifest-installer-size" &&
               Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload(size: 0)), trusted, Repo)) == "manifest-installer-size",
            "Installer sizes outside 1 byte to 200 MB are rejected.");
        Assert(Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload(sha: new string('A', 64))), trusted, Repo)) == "manifest-installer-hash" &&
               Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload(sha: new string('a', 63))), trusted, Repo)) == "manifest-installer-hash",
            "Only a 64-digit lowercase SHA-256 is accepted.");
        Assert(Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload(extra: ",\"run\":\"cmd.exe\"")), trusted, Repo)) == "manifest-malformed" &&
               Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload(extra: ",\"product\":\"DRIFTR\"")), trusted, Repo)) == "manifest-malformed",
            "Signed payloads with unknown or duplicated fields are rejected.");
        Assert(Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload(notesEn: "bad\u0007bell")), trusted, Repo)) == "manifest-notes" &&
               Rejection(() => UpdateManifest.Verify(SignRaw(key, Payload(notesEn: new string('x', UpdateManifest.MaxNotesLength + 1))), trusted, Repo)) == "manifest-notes",
            "Release notes with control characters or over 4,000 characters are rejected.");
        Assert(Rejection(() => UpdateManifest.Verify(new byte[UpdateManifest.MaxDocumentBytes + 1], trusted, Repo)) == "manifest-size" &&
               Rejection(() => UpdateManifest.Verify("not json"u8, trusted, Repo)) == "manifest-malformed",
            "Oversized or malformed manifest documents are rejected before any key is used.");
        key.Dispose(); other.Dispose();
    }

    static void TestAssetSelection()
    {
        byte[] installer = Installer(), manifest = new byte[512];
        AvailableUpdate good = Release("2.3.0", installer, manifest);
        Assert(UpdateService.SelectAssets(good, UpdateEndpoint.Production) is { } pair &&
               pair.Installer.Name == "DRIFTR-Setup-2.3.0.exe" && pair.Manifest.Name == UpdateManifest.AssetName,
            "A release with exactly the installer and the manifest at their official download URLs is selected.");
        Assert(UpdateService.SelectAssets(Release("2.3.0", installer, manifest,
                [new ReleaseAsset("SHA256SUMS.txt", 100, Asset("v2.3.0", "SHA256SUMS.txt"), "uploaded")]), UpdateEndpoint.Production) is not null,
            "Other assets are ignored (never downloaded) rather than trusted.");

        AvailableUpdate With(Func<ReleaseAsset, ReleaseAsset> change) => good with
        {
            Assets = good.Assets!.Select(asset => asset.Name.EndsWith(".exe", StringComparison.Ordinal) ? change(asset) : asset).ToArray(),
        };
        var rejected = new (string Case, AvailableUpdate Update)[]
        {
            ("a duplicated installer", Release("2.3.0", installer, manifest, [new ReleaseAsset("drifTR-setup-2.3.0.exe", 1, Asset("v2.3.0", "drifTR-setup-2.3.0.exe"), "uploaded")])),
            ("an installer on another host", With(a => a with { DownloadUrl = new Uri("https://example.com/aliriojunior/DRIFTR/releases/download/v2.3.0/DRIFTR-Setup-2.3.0.exe") })),
            ("an installer over HTTP", With(a => a with { DownloadUrl = new Uri("http://github.com/aliriojunior/DRIFTR/releases/download/v2.3.0/DRIFTR-Setup-2.3.0.exe") })),
            ("an installer from another repository", With(a => a with { DownloadUrl = new Uri("https://github.com/someone/DRIFTR/releases/download/v2.3.0/DRIFTR-Setup-2.3.0.exe") })),
            ("an installer under another tag", With(a => a with { DownloadUrl = Asset("v2.2.9", "DRIFTR-Setup-2.3.0.exe") })),
            ("an installer still uploading", With(a => a with { State = "starter" })),
            ("an empty installer", With(a => a with { Size = 0 })),
            ("an installer over 200 MB", With(a => a with { Size = UpdateManifest.MaxInstallerBytes + 1 })),
            ("a release without a manifest", good with { Assets = good.Assets!.Where(a => a.Name.EndsWith(".exe", StringComparison.Ordinal)).ToArray() }),
            ("a tag that differs from the version", good with { TagName = "2.3.0" }),
            ("a release without assets", good with { Assets = null }),
        };
        foreach ((string description, AvailableUpdate update) in rejected)
            Assert(UpdateService.SelectAssets(update, UpdateEndpoint.Production) is null, $"Automatic installation is not offered for {description}.");
    }

    static void TestTransportPolicy()
    {
        UpdateTransportPolicy policy = UpdateTransportPolicy.GitHub;
        Assert(policy.IsAllowed(new Uri("https://github.com/aliriojunior/DRIFTR/releases/download/v2.3.0/x.exe")) &&
               policy.IsAllowed(new Uri("https://objects.githubusercontent.com/github-production-release-asset/1?X-Amz=1")) &&
               policy.IsAllowed(new Uri("https://release-assets.githubusercontent.com/github-production-release-asset/1?sp=r")),
            "GitHub and its two release-asset hosts are allowed over HTTPS.");
        foreach (string uri in new[]
                 {
                     "http://github.com/a", "https://github.com:8443/a", "https://user:pass@github.com/a", "https://github.com.evil.example/a",
                     "https://140.82.112.3/a", "https://raw.githubusercontent.com/a", "ftp://github.com/a", "https://github.com/a#frag", "file:///C:/x.exe",
                 })
            Assert(!policy.IsAllowed(new Uri(uri)), $"The update transport refuses {uri}.");
        UpdateTransportPolicy loopback = UpdateTransportPolicy.LoopbackForTests(5555);
        Assert(loopback.IsAllowed(new Uri("http://127.0.0.1:5555/download/x")) && !loopback.IsAllowed(new Uri("http://127.0.0.1:5556/x")) &&
               !loopback.IsAllowed(new Uri("https://github.com/a")) && !loopback.IsAllowed(new Uri("http://localhost:5555/x")),
            "The test-only loopback policy allows one 127.0.0.1 port and nothing else.");
        Assert(UpdateEndpoint.Current.Policy == UpdateTransportPolicy.GitHub && UpdateEndpoint.Current.ReleasesApi == AppConfig.UpdateReleasesApiUri,
            "Without the isolated harness variable, the updater uses the production GitHub endpoint.");
    }

    static async Task TestOfferPreparationAsync(string root)
    {
        (ECDsa key, Dictionary<string, byte[]> trusted) = NewKey();
        byte[] installer = Installer();
        async Task<UpdateOffer> Offer(byte[] manifest, AvailableUpdate update, bool installed = true, string current = "2.2.0")
        {
            var handler = new FakeHandler((request, _) => Task.FromResult(
                request.RequestUri!.AbsolutePath.EndsWith(UpdateManifest.AssetName, StringComparison.Ordinal) ? Bytes(manifest) : Bytes([], HttpStatusCode.NotFound)));
            using var service = new UpdateService(new UpdateFolder(root), UpdateEndpoint.Production, trusted,
                new UpdateDownloader(UpdateTransportPolicy.GitHub, handler), () => installed);
            return await service.PrepareOfferAsync(V(current), update, CancellationToken.None);
        }
        byte[] good = Signed(key, "2.3.0", installer);
        UpdateOffer offer = await Offer(good, Release("2.3.0", installer, good));
        Assert(offer.CanInstall && offer.Manifest!.Version.ToString() == "2.3.0" && offer.ManualReason is null,
            "A signed release that matches its assets is offered for in-place installation.");
        Assert((await Offer(good, Release("2.3.0", installer, good), installed: false)).ManualReason == "not-installed",
            "A copy not running from its registered installation folder is offered the release page only.");
        byte[] other = Signed(key, "2.3.1", installer);
        Assert((await Offer(other, Release("2.3.0", installer, other))).ManualReason == "manifest-release-mismatch",
            "A manifest for another version than the release is not trusted for it.");
        byte[] bigger = Signed(key, "2.3.0", Installer(8192));
        Assert((await Offer(bigger, Release("2.3.0", installer, bigger))).ManualReason == "manifest-asset-mismatch",
            "A manifest whose installer size differs from the release asset is rejected.");
        byte[] old = Signed(key, "2.2.0", installer);
        Assert((await Offer(old, Release("2.2.0", installer, old))).ManualReason == "manifest-downgrade",
            "A signed manifest for the installed (or an older) version is never offered: no downgrade or reinstall.");
        (ECDsa stranger, _) = NewKey();
        byte[] forged = Signed(stranger, "2.3.0", installer);
        UpdateOffer unverified = await Offer(forged, Release("2.3.0", installer, forged));
        Assert(!unverified.CanInstall && unverified.ManualReason == "manifest-signature" &&
               MainWindowText("update.manual.unverified"),
            "An unverifiable manifest falls back to the official release page and says so.");
        key.Dispose(); stranger.Dispose();
    }

    static bool MainWindowText(string key) => !string.IsNullOrWhiteSpace(UiText.Get(key, UiLanguage.English)) && !string.IsNullOrWhiteSpace(UiText.Get(key, UiLanguage.Portuguese));

    static async Task TestDownloaderAsync(string root)
    {
        byte[] installer = Installer(300_000);
        byte[] sha = SHA256.HashData(installer);
        var folder = new UpdateFolder(root);
        const string name = "DRIFTR-Setup-2.3.0.exe";
        Uri start = Asset("v2.3.0", name);
        async Task<string> Run(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder, long size = 0, byte[]? hash = null,
            CancellationToken token = default, TimeSpan? idle = null)
        {
            using var downloader = new UpdateDownloader(UpdateTransportPolicy.GitHub, new FakeHandler(responder), idle);
            return await downloader.DownloadInstallerAsync(start, folder, name, size == 0 ? installer.Length : size, hash ?? sha, null, token);
        }
        bool Leftovers() => Directory.EnumerateFiles(folder.Directory).Any(path => path.EndsWith(".partial", StringComparison.Ordinal) ||
                                                                                   Path.GetFileName(path) == name);
        void Reset() { foreach (string path in Directory.EnumerateFiles(folder.Directory)) File.Delete(path); }

        var hops = new List<string>();
        string path = await Run((request, _) =>
        {
            hops.Add(request.RequestUri!.Host);
            return Task.FromResult(request.RequestUri.Host == "github.com"
                ? Redirect("https://release-assets.githubusercontent.com/github-production-release-asset/1?sig=x")
                : Bytes(installer));
        });
        Assert(path == folder.PathFor(name) && File.ReadAllBytes(path).SequenceEqual(installer) && !File.Exists(path + ".partial") &&
               hops.SequenceEqual(["github.com", "release-assets.githubusercontent.com"]),
            "The installer follows GitHub's redirect to its asset host and lands under its final name only after verification.");
        string zone = File.ReadAllText(path + ":Zone.Identifier");
        Assert(zone.Contains("ZoneId=3", StringComparison.Ordinal) && zone.Contains("HostUrl=https://github.com/aliriojunior/DRIFTR/releases/download/v2.3.0/DRIFTR-Setup-2.3.0.exe", StringComparison.Ordinal),
            "The verified installer carries the Internet-zone mark, so SmartScreen evaluates it like a browser download.");
        Reset();

        var redirects = new (string Case, string Location)[]
        {
            ("to HTTP", "http://release-assets.githubusercontent.com/x"),
            ("to another host", "https://evil.example/x.exe"),
            ("to a look-alike host", "https://release-assets.githubusercontent.com.evil.example/x"),
            ("with credentials", "https://user:pw@objects.githubusercontent.com/x"),
            ("to a file URL", "file:///C:/Windows/System32/cmd.exe"),
        };
        foreach ((string description, string location) in redirects)
        {
            Assert(await DownloadRejection(() => Run((_, _) => Task.FromResult(Redirect(location)))) == "download-redirect" && !Leftovers(),
                $"A redirect {description} is refused and leaves no file.");
        }
        int count = 0;
        Assert(await DownloadRejection(() => Run((_, _) => Task.FromResult(Redirect($"https://github.com/r/{++count}")))) == "download-redirect" &&
               count == UpdateDownloader.MaxRedirects + 1,
            "A redirect chain is followed at most five times, then refused.");
        Assert(await DownloadRejection(() => Run((_, _) => Task.FromResult(Bytes(installer, HttpStatusCode.NotFound)))) == "download-http" && !Leftovers(),
            "A non-200 response is a failed download.");
        Assert(await DownloadRejection(() => Run((_, _) => Task.FromResult(Bytes(installer[..^1])))) == "download-size-mismatch" && !Leftovers(),
            "A declared length that differs from the signed size is refused before writing.");
        Assert(await DownloadRejection(() => Run((_, _) => Task.FromResult(Bytes([.. installer, 1, 2, 3], contentLength: false)))) == "download-size-mismatch" && !Leftovers(),
            "A body longer than the signed size is cut off and deleted.");
        Assert(await DownloadRejection(() => Run((_, _) => Task.FromResult(Bytes(installer[..^10], contentLength: false)))) == "download-size-mismatch" && !Leftovers(),
            "A truncated body is deleted.");
        byte[] tampered = installer.ToArray();
        tampered[1234] ^= 0x40;
        Assert(await DownloadRejection(() => Run((_, _) => Task.FromResult(Bytes(tampered)))) == "download-hash-mismatch" && !Leftovers(),
            "A body of the right size with one altered byte fails SHA-256 and is deleted.");
        Assert(await DownloadRejection(() => Run((_, _) => Task.FromResult(Bytes(installer)), size: UpdateManifest.MaxInstallerBytes + 1)) == "download-too-large",
            "Downloads over the 200 MB cap are refused.");

        using (var cancel = new CancellationTokenSource())
        {
            bool cancelled = false;
            try
            {
                await Run((_, _) =>
                {
                    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(installer[..1000])) };
                    cancel.CancelAfter(100);
                    return Task.FromResult(response);
                }, token: cancel.Token, idle: TimeSpan.FromSeconds(30));
            }
            catch (OperationCanceledException) { cancelled = true; }
            Assert(cancelled && !Leftovers(), "Cancel download stops the transfer and removes the partial file.");
        }
        Assert(await DownloadRejection(() => Run((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
               { Content = new StreamContent(new StallingStream(installer[..1000])) }), idle: TimeSpan.FromMilliseconds(150))) == "download-stalled" && !Leftovers(),
            "A connection that stops sending data times out and leaves no file.");

        // An existing final file (an older or planted copy) is replaced only by a fully verified download.
        Directory.CreateDirectory(folder.Directory);
        File.WriteAllText(folder.PathFor(name), "planted");
        await Run((_, _) => Task.FromResult(Bytes(installer)));
        Assert(File.ReadAllBytes(folder.PathFor(name)).SequenceEqual(installer), "A planted file under the installer name is replaced by the verified download.");
        Reset();

        using (var small = new UpdateDownloader(UpdateTransportPolicy.GitHub, new FakeHandler((_, _) => Task.FromResult(Bytes(new byte[70_000], contentLength: false)))))
            Assert(await DownloadRejection(() => small.DownloadSmallAsync(start, UpdateManifest.MaxDocumentBytes, CancellationToken.None)) == "download-too-large",
                "The manifest download is capped at 64 KB.");
    }

    static void TestFolderSafety(string root)
    {
        var folder = new UpdateFolder(root);
        folder.EnsureSafe();
        foreach (string bad in new[] { @"..\x.exe", "a/b.exe", @"C:\x.exe", "x.exe:stream", "", ".", "x.exe.", "x.exe " })
        {
            bool refused;
            try { folder.PathFor(bad); refused = false; }
            catch (UpdateDownloadException) { refused = true; }
            Assert(refused, $"The update folder refuses the file name '{bad}'.");
        }

        byte[] installer = Installer(50_000);
        byte[] sha = SHA256.HashData(installer);
        const string name = "DRIFTR-Setup-2.3.0.exe";
        File.WriteAllBytes(folder.PathFor(name), installer);
        using (FileStream handle = folder.OpenVerified(name, installer.Length, sha))
        {
            bool writeBlocked, deleteBlocked;
            try { File.WriteAllText(folder.PathFor(name), "swap"); writeBlocked = false; } catch (IOException) { writeBlocked = true; }
            try { File.Delete(folder.PathFor(name)); deleteBlocked = !File.Exists(folder.PathFor(name)) ? false : true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { deleteBlocked = true; }
            bool renameBlocked;
            try { File.Move(folder.PathFor(name), folder.PathFor("moved.exe")); renameBlocked = false; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { renameBlocked = true; }
            Assert(writeBlocked && deleteBlocked && renameBlocked && handle.Length == installer.Length,
                "While the verified handle is open the installer cannot be overwritten, deleted or renamed (no swap before execution).");
        }
        byte[] swapped = installer.ToArray();
        swapped[^1] ^= 1;
        File.WriteAllBytes(folder.PathFor(name), swapped);
        bool substitution;
        try { folder.OpenVerified(name, installer.Length, sha).Dispose(); substitution = false; }
        catch (UpdateDownloadException error) { substitution = error.Reason == "download-substituted"; }
        Assert(substitution, "An installer changed after download fails the check made immediately before execution.");

        // Stale files are removed; the current installer, unrelated files and subfolders are kept.
        File.WriteAllBytes(folder.PathFor(name), installer);
        File.WriteAllText(folder.PathFor("DRIFTR-Setup-2.2.9.exe"), "old");
        File.WriteAllText(folder.PathFor("DRIFTR-Setup-2.3.0.exe.partial"), "half");
        File.WriteAllText(folder.PathFor("install-2.2.9.log"), "log");
        File.SetLastWriteTimeUtc(folder.PathFor("install-2.2.9.log"), DateTime.UtcNow.AddDays(-40));
        File.WriteAllText(folder.PathFor("install-2.3.0.log"), "log");
        File.WriteAllText(folder.PathFor("notes.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(folder.Directory, "sub"));
        File.WriteAllText(Path.Combine(folder.Directory, "sub", "DRIFTR-Setup-1.0.0.exe"), "keep");
        int removed = folder.CleanUp(name, DateTimeOffset.UtcNow);
        Assert(removed == 3 && File.Exists(folder.PathFor(name)) && File.Exists(folder.PathFor("install-2.3.0.log")) &&
               File.Exists(folder.PathFor("notes.txt")) && File.Exists(Path.Combine(folder.Directory, "sub", "DRIFTR-Setup-1.0.0.exe")),
            "Cleanup removes interrupted, superseded and month-old files only, never subfolders or unrelated files.");

        // A junction in place of the Updates folder is refused, and its target is never written or cleaned.
        string junctionRoot = Path.Combine(root, "junction-data");
        string target = Path.Combine(root, "elsewhere");
        Directory.CreateDirectory(junctionRoot);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "DRIFTR-Setup-0.0.1.exe"), "victim");
        using (Process mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(junctionRoot, UpdateFolder.FolderName)}\" \"{target}\"")
               { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            mklink.WaitForExit();
        var junctioned = new UpdateFolder(junctionRoot);
        bool refusedJunction;
        try { junctioned.EnsureSafe(); refusedJunction = false; }
        catch (UpdateDownloadException error) { refusedJunction = error.Reason == "download-folder"; }
        Assert(refusedJunction && junctioned.CleanUp(null, DateTimeOffset.UtcNow) == 0 && File.Exists(Path.Combine(target, "DRIFTR-Setup-0.0.1.exe")),
            "An Updates folder replaced by a junction is refused, and the junction target is left untouched.");
        Directory.Delete(Path.Combine(junctionRoot, UpdateFolder.FolderName));
    }

    static void TestPendingUpdates(string root)
    {
        var folder = new UpdateFolder(root);
        DateTimeOffset now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        PendingUpdateStore.Write(folder, new PendingUpdate("2.2.0", "2.3.0", now, "install-2.3.0.log"));
        (PendingUpdateOutcome outcome, PendingUpdate? pending) = PendingUpdateStore.Consume(folder, V("2.3.0"), now.AddMinutes(2));
        Assert(outcome == PendingUpdateOutcome.Installed && pending!.FromVersion == "2.2.0" && !File.Exists(folder.PathFor(PendingUpdateStore.FileName)),
            "After a successful upgrade the next launch reports the new version once and removes the record.");
        PendingUpdateStore.Write(folder, new PendingUpdate("2.2.0", "2.3.0", now, "install-2.3.0.log"));
        Assert(PendingUpdateStore.Consume(folder, V("2.2.0"), now.AddMinutes(2)).Outcome == PendingUpdateOutcome.NotInstalled,
            "A cancelled, failed or interrupted installation is reported at the next launch with recovery steps.");
        Assert(PendingUpdateStore.Consume(folder, V("2.2.0"), now).Outcome == PendingUpdateOutcome.None, "The outcome is reported only once.");
        PendingUpdateStore.Write(folder, new PendingUpdate("2.2.0", "2.3.0", now.AddDays(-20), "x"));
        Assert(PendingUpdateStore.Consume(folder, V("2.2.0"), now).Outcome == PendingUpdateOutcome.None, "A record older than 14 days is discarded silently.");
        File.WriteAllText(folder.PathFor(PendingUpdateStore.FileName), "{garbage");
        Assert(PendingUpdateStore.Consume(folder, V("2.2.0"), now).Outcome == PendingUpdateOutcome.None && !File.Exists(folder.PathFor(PendingUpdateStore.FileName)),
            "A damaged record is ignored and removed.");
    }

    static void TestInstallLocationAndLauncher()
    {
        string installed = Path.Combine(Path.GetTempPath(), "DRIFTR-test-install", "Programs", "DRIFTR");
        Assert(UpdateInstallLocation.IsRegisteredInstall(installed + @"\", installed) &&
               UpdateInstallLocation.IsRegisteredInstall(installed.ToUpperInvariant(), installed + Path.DirectorySeparatorChar),
            "The registered installation folder matches regardless of case and a trailing separator.");
        Assert(!UpdateInstallLocation.IsRegisteredInstall(null, installed) && !UpdateInstallLocation.IsRegisteredInstall("", installed) &&
               !UpdateInstallLocation.IsRegisteredInstall(installed + "-copy", installed) &&
               !UpdateInstallLocation.IsRegisteredInstall(Path.Combine(installed, "sub"), installed),
            "A portable copy, another folder or an unregistered build is not upgraded in place.");
        string preview = Path.Combine(Path.GetTempPath(), "Programs", "DRIFTR-OwnerPreview");
        Assert(!UpdateInstallLocation.IsRegisteredInstall(preview, preview),
            "An owner preview folder is never treated as the public installation, even if registered.");
        Assert(UpdateInstallLocation.InstallerAppId == "{7B167009-F34A-4CAD-829E-47310861AA48}" &&
               UpdateInstallLocation.UninstallKey.EndsWith(@"\{7B167009-F34A-4CAD-829E-47310861AA48}_is1", StringComparison.Ordinal),
            "The registered-install check uses the permanent public installer identity.");
        Assert(!UpdateInstallLocation.SupportsInPlaceUpdate(),
            "A development build outside the isolated harness never upgrades itself in place.");

        string args = UpdateLauncher.Arguments(@"C:\Users\Test User\AppData\Local\DRIFTR\Updates\install-2.3.0.log");
        Assert(args.Contains("/SILENT", StringComparison.Ordinal) && args.Contains("/SUPPRESSMSGBOXES", StringComparison.Ordinal) &&
               args.Contains("/NORESTART", StringComparison.Ordinal) && args.Contains("/CLOSEAPPLICATIONS", StringComparison.Ordinal) &&
               args.Contains("/DRIFTRRELAUNCH=1", StringComparison.Ordinal) &&
               args.Contains("\"/LOG=C:\\Users\\Test User\\AppData\\Local\\DRIFTR\\Updates\\install-2.3.0.log\"", StringComparison.Ordinal) &&
               !args.Contains("/DIR", StringComparison.OrdinalIgnoreCase) && !args.Contains("VERYSILENT", StringComparison.Ordinal),
            "The installer runs visibly (/SILENT progress), in the registered folder, with relaunch and a log; no folder override.");
        Assert(MainWindowFailureKeys(), "Every download failure maps to a localized recovery message.");
    }

    static bool MainWindowFailureKeys() => new[]
    {
        "download-hash-mismatch", "download-size-mismatch", "download-substituted", "download-too-large", "download-disk-space",
        "download-folder", "download-name", "download-network", "download-timeout", "download-stalled", "download-http", "download-io", "other",
    }.All(reason => MainWindowText(PokeQuad.MainWindow.FailureKey(reason)));

    static void TestNotificationRules()
    {
        DateTimeOffset now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        Assert(UpdateChecker.ShouldNotifyAutomatically(null, V("2.3.0"), null, now) &&
               !UpdateChecker.ShouldNotifyAutomatically("2.3.0", V("2.3.0"), null, now) &&
               !UpdateChecker.ShouldNotifyAutomatically("2.3.0", V("2.3.0"), now.AddHours(1), now) &&
               UpdateChecker.ShouldNotifyAutomatically("2.3.0", V("2.3.0"), now.AddHours(-1), now) &&
               UpdateChecker.ShouldNotifyAutomatically("2.3.0", V("2.3.1"), now.AddHours(5), now) &&
               UpdateChecker.ReminderDelay == TimeSpan.FromHours(24),
            "A new version is offered once; Remind me later offers it again after 24 hours; a newer version is offered at once.");
        bool HasUpdate(string current, string remote) => UpdateChecker.SelectUpdate(V(current),
            [new PublishedRelease($"v{remote}", false, false, new Uri($"https://github.com/{Repo}/releases/tag/v{remote}"))]) is not null;
        Assert(HasUpdate("2.1.1", "2.2.0") && HasUpdate("2.1.0", "2.2.0") && HasUpdate("2.0.1", "2.2.0") && !HasUpdate("2.2.0", "2.2.0") && !HasUpdate("2.2.0", "2.1.1"),
            "DRIFTR 2.1.1 (and 2.1.0/2.0.1) discover 2.2.0 through the release-page flow; 2.2.0 never offers itself or 2.1.1.");
        Assert(HasUpdate("2.2.0", "2.2.1") && !HasUpdate("2.2.1", "2.2.1") && !HasUpdate("2.2.1", "2.2.0"),
            "DRIFTR 2.2.0 discovers 2.2.1 (the first in-app update); 2.2.1 never offers itself or 2.2.0.");
        Assert(UpdateChecker.CurrentVersionText == "2.2.1", "This build reports version 2.2.1.");
    }

    static void TestInstallerDefinition()
    {
        string definition = File.ReadAllText(Path.Combine(RepositoryRoot(), "Installer", "DRIFTR.iss"));
        Assert(definition.Contains("AppId={{7B167009-F34A-4CAD-829E-47310861AA48}", StringComparison.Ordinal) &&
               definition.Contains("#define MyAppVersion \"2.2.1\"", StringComparison.Ordinal) &&
               definition.Contains("UsePreviousAppDir=yes", StringComparison.Ordinal) && definition.Contains("CloseApplications=yes", StringComparison.Ordinal),
            "The 2.2.1 installer keeps the permanent identity and upgrades the existing folder in place.");
        Assert(definition.Contains("Parameters: \"--after-update\"; Flags: nowait postinstall skipifnotsilent; Check: RelaunchRequested", StringComparison.Ordinal) &&
               definition.Contains("ExpandConstant('{param:DRIFTRRELAUNCH|0}') = '1'", StringComparison.Ordinal) &&
               !definition.Contains("skipifsilent", StringComparison.Ordinal) && !definition.Contains("runascurrentuser", StringComparison.Ordinal),
            "DRIFTR is reopened only after a silent in-app update that asked for it; interactive installs are unchanged.");
        Assert(PokeQuad.App.AfterUpdateArgument == "--after-update", "The relaunch argument matches the installer's [Run] entry.");
    }

    static void TestUpdateText()
    {
        string[] keys =
        [
            "update.window", "update.overline", "update.title.available", "update.title.downloading", "update.title.verifying", "update.title.ready",
            "update.title.confirm", "update.title.failed", "update.title.installed", "update.title.notInstalled", "update.installedVersion",
            "update.availableVersion", "update.size", "update.notes", "update.trust", "update.background", "update.progress", "update.verifyingDetail",
            "update.readyDetail", "update.confirm.none", "update.confirm.one", "update.confirm.many", "update.otherWindows",
            "update.manual.not-installed", "update.manual.no-manifest", "update.manual.unavailable", "update.manual.unverified",
            "update.failed.launch", "update.installedDetail", "update.notInstalledDetail", "update.upToDate", "update.checkFailed",
            "update.downloadInstall", "update.remind", "update.cancelDownload", "update.hide", "update.install", "update.later",
            "update.confirmInstall", "update.cancel", "update.retry", "update.close", "update.releasePage",
        ];
        Assert(keys.All(MainWindowText), "Every update dialog text exists in English and Portuguese.");
        string trust = UiText.Get("update.trust", UiLanguage.English);
        Assert(!trust.Contains("Authenticode-signed", StringComparison.Ordinal) && trust.Contains("no code-signing certificate", StringComparison.Ordinal) &&
               trust.Contains("SmartScreen", StringComparison.Ordinal),
            "The dialog never claims the installer is code-signed and explains the expected SmartScreen prompt.");
    }

    static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "PokeQuad.csproj"))) return directory.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }

    static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS: {message}");
    }
}
