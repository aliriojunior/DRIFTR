// Isolated end-to-end test of the DRIFTR in-app updater.
//
//   driftr-updater-e2e --work <dir> --old <DRIFTR-Setup-9.0.0.exe> --new <DRIFTR-Setup-9.0.1.exe> [--attended]
//
// Both installers come from tools/updater-e2e/Build-UpdaterE2E.ps1: harness builds (-p:DriftrUpdaterE2E=true) packaged
// under a separate installer identity, folder and Start menu group, so the real DRIFTR installation, its data and its
// registration are never touched (the driver records them before and compares after). The release feed is a loopback
// server; the manifest is signed with a throwaway in-memory key whose public half is passed to the harness build only.
//
// Phases: install 9.0.0 → tampered download is rejected → genuine update installs 9.0.1 in place and relaunches it →
// an interrupted update is reported → uninstall. Without --attended the harness removes the Internet-zone mark before
// launching (SmartScreen would wait for a click on this unsigned local build); --attended keeps it, for a person to answer.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using PokeQuad.Models;
using PokeQuad.Services.Updates;

const string E2EAppId = "{6E2B4C1A-91D7-4F3E-A5C8-2D7B0E9F4A13}";
const string PublicAppId = "{7B167009-F34A-4CAD-829E-47310861AA48}";
const string UninstallRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";
const string Repository = "aliriojunior/DRIFTR";
string e2eKey = UninstallRoot + E2EAppId + "_is1";

var options = new Dictionary<string, string>(StringComparer.Ordinal);
bool attended = false;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--attended") { attended = true; continue; }
    if (i + 1 < args.Length && args[i].StartsWith("--", StringComparison.Ordinal)) options[args[i][2..]] = args[++i];
}
string work = Path.GetFullPath(options["work"]);
string oldInstaller = Path.GetFullPath(options["old"]);
string newInstaller = Path.GetFullPath(options["new"]);
Directory.CreateDirectory(work);
string report = Path.Combine(work, "e2e-report.txt");
var log = new List<string>();
int failures = 0;
void Check(bool condition, string message)
{
    string line = (condition ? "PASS: " : "FAIL: ") + message;
    if (!condition) failures++;
    log.Add(line);
    Console.WriteLine(line);
}
void Note(string message) { log.Add("NOTE: " + message); Console.WriteLine("NOTE: " + message); }

string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
string installDir = Path.Combine(localAppData, "Programs", "DRIFTR-UpdaterE2E");
string dataRoot = Path.Combine(work, "data");
string legacyRoot = Path.Combine(work, "legacy");
string resultFile = Path.Combine(work, "harness-results.txt");

// ---------------------------------------------------------------- the real installation, recorded read-only
string Snapshot()
{
    var text = new StringBuilder();
    using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(UninstallRoot + PublicAppId + "_is1"))
        text.Append($"registered={key?.GetValue("DisplayVersion")}|{key?.GetValue("InstallLocation")};");
    string exe = Path.Combine(localAppData, "Programs", "DRIFTR", "DRIFTR.exe");
    if (File.Exists(exe)) text.Append($"exe={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exe)))};");
    foreach (string dir in new[] { Path.Combine(localAppData, "DRIFTR"), Path.Combine(localAppData, "RyVex") })
        if (Directory.Exists(dir))
            foreach (string file in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = false }).Order())
                text.Append($"{Path.GetFileName(file)}={File.GetLastWriteTimeUtc(file):O};");
    return text.ToString();
}
string before = Snapshot();
Check(!Directory.Exists(installDir) && Registry.CurrentUser.OpenSubKey(e2eKey) is null,
    "Start: no earlier harness installation is present (separate identity and folder).");

// ---------------------------------------------------------------- fixtures
byte[] installerBytes = File.ReadAllBytes(newInstaller);
using ECDsa signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
const string keyId = "e2e-throwaway-key";
SemanticVersion.TryParse("9.0.1", out SemanticVersion? newVersion);
byte[] manifest = UpdateManifest.CreateSigned(signingKey, keyId, Repository, newVersion!, installerBytes.Length, SHA256.HashData(installerBytes),
    DateTimeOffset.UtcNow, new UpdateNotes("Harness release 9.0.1.", "Versão de teste 9.0.1."));
string publicKey = $"{keyId}={Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo())}";
Check(Path.GetFileName(newInstaller) == "DRIFTR-Setup-9.0.1.exe", "The controlled newer installer has the exact expected name.");

Directory.CreateDirectory(Path.Combine(dataRoot, "Licensing"));
File.WriteAllText(Path.Combine(dataRoot, "e2e-sentinel.txt"), "synthetic harness data " + Guid.NewGuid());
File.WriteAllText(Path.Combine(dataRoot, "Licensing", "device.json"), "{\"synthetic\":\"" + Guid.NewGuid() + "\"}");
string DataFingerprint() => string.Join(";", new[] { "e2e-sentinel.txt", Path.Combine("Licensing", "device.json") }
    .Select(name => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(dataRoot, name))))));
string dataBefore = DataFingerprint();

// ---------------------------------------------------------------- loopback release feed
bool tamper = false;
var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;
var served = new List<string>();
string FeedJson() => JsonSerializer.Serialize(new object[]
{
    new
    {
        tag_name = "v9.0.1", draft = false, prerelease = false, html_url = $"https://github.com/{Repository}/releases/tag/v9.0.1",
        assets = new object[]
        {
            new { name = "DRIFTR-Setup-9.0.1.exe", size = installerBytes.Length, state = "uploaded",
                  browser_download_url = $"http://127.0.0.1:{port}/download/v9.0.1/DRIFTR-Setup-9.0.1.exe" },
            new { name = UpdateManifest.AssetName, size = manifest.Length, state = "uploaded",
                  browser_download_url = $"http://127.0.0.1:{port}/download/v9.0.1/{UpdateManifest.AssetName}" },
        },
    },
    new { tag_name = "v9.1.0-rc.1", draft = false, prerelease = true, html_url = $"https://github.com/{Repository}/releases/tag/v9.1.0-rc.1", assets = Array.Empty<object>() },
    new { tag_name = "v9.2.0", draft = true, prerelease = false, html_url = $"https://github.com/{Repository}/releases/tag/v9.2.0", assets = Array.Empty<object>() },
});
_ = Task.Run(async () =>
{
    while (true)
    {
        TcpClient client;
        try { client = await listener.AcceptTcpClientAsync(); } catch { return; }
        _ = Task.Run(async () =>
        {
            using (client)
            await using (NetworkStream stream = client.GetStream())
            {
                var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                string? requestLine = await reader.ReadLineAsync();
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                string path = requestLine?.Split(' ').ElementAtOrDefault(1) ?? "/";
                lock (served) served.Add(path);
                (int status, string type, byte[] body, string? location) = path switch
                {
                    $"/repos/{Repository}/releases?per_page=30" => (200, "application/json", Encoding.UTF8.GetBytes(FeedJson()), null),
                    $"/download/v9.0.1/{UpdateManifest.AssetName}" => (200, "application/octet-stream", manifest, null),
                    "/download/v9.0.1/DRIFTR-Setup-9.0.1.exe" => (302, "text/plain", Array.Empty<byte>(), $"http://127.0.0.1:{port}/blob/installer"),
                    "/blob/installer" => (200, "application/octet-stream", tamper ? Tampered(installerBytes) : installerBytes, null),
                    _ => (404, "text/plain", Array.Empty<byte>(), null),
                };
                string head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 302 ? "Found" : "Not Found")}\r\nContent-Type: {type}\r\n" +
                              $"Content-Length: {body.Length}\r\n{(location is null ? "" : $"Location: {location}\r\n")}Connection: close\r\n\r\n";
                try
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                    await stream.WriteAsync(body);
                }
                catch (IOException) { }
            }
        });
    }
});
static byte[] Tampered(byte[] bytes) { byte[] copy = bytes.ToArray(); copy[copy.Length / 2] ^= 0x5A; return copy; }

// ---------------------------------------------------------------- helpers
int Run(string file, string arguments, int timeoutSeconds = 300)
{
    using Process process = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false })!;
    if (!process.WaitForExit(timeoutSeconds * 1000)) { process.Kill(true); return -1; }
    return process.ExitCode;
}
string? Registered(string name)
{
    using RegistryKey? key = Registry.CurrentUser.OpenSubKey(e2eKey);
    return key?.GetValue(name) as string;
}
string[] Blocks() => File.Exists(resultFile)
    ? File.ReadAllText(resultFile).Split("---", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    : [];
Dictionary<string, string> Fields(string block) => block.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(line => line.Split('=', 2)).Where(parts => parts.Length == 2).GroupBy(parts => parts[0]).ToDictionary(g => g.Key, g => g.Last()[1]);
int StartHarness(string arguments = "")
{
    var start = new ProcessStartInfo(Path.Combine(installDir, "DRIFTR.exe"), arguments) { UseShellExecute = false };
    start.Environment["DRIFTR_DATA_ROOT"] = dataRoot;
    start.Environment["DRIFTR_LEGACY_DATA_ROOT"] = legacyRoot;
    start.Environment["DRIFTR_UPDATE_E2E_RESULT"] = resultFile;
    start.Environment["DRIFTR_UPDATE_TEST_FEED_PORT"] = port.ToString();
    start.Environment["DRIFTR_UPDATE_TEST_PUBLIC_KEY"] = publicKey;
    start.Environment["DRIFTR_UPDATE_TEST_UNINSTALL_KEY"] = e2eKey;
    start.Environment["DRIFTR_UPDATE_E2E_UNATTENDED"] = attended ? "0" : "1";
    using Process process = Process.Start(start)!;
    process.WaitForExit(120_000);
    return process.HasExited ? process.ExitCode : -1;
}
bool WaitFor(Func<bool> condition, int seconds)
{
    for (int i = 0; i < seconds * 4; i++) { if (condition()) return true; Thread.Sleep(250); }
    return condition();
}
int HarnessProcesses() => Process.GetProcessesByName("DRIFTR").Count(process =>
{
    using (process) { try { return string.Equals(Path.GetDirectoryName(process.MainModule?.FileName), installDir, StringComparison.OrdinalIgnoreCase); } catch { return false; } }
});

try
{
    // ------------------------------------------------------------ phase 1: install 9.0.0 under the harness identity
    Check(Run(oldInstaller, $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART \"/LOG={Path.Combine(work, "install-9.0.0.log")}\"") == 0 &&
          Registered("DisplayVersion") == "9.0.0" &&
          string.Equals(Path.TrimEndingDirectorySeparator(Registered("InstallLocation") ?? ""), installDir, StringComparison.OrdinalIgnoreCase),
        "Harness 9.0.0 installs silently into its own folder and registers under its own identity.");
    Check(HarnessProcesses() == 0, "A silent install without /DRIFTRRELAUNCH=1 does not start DRIFTR.");

    // ------------------------------------------------------------ phase 2: a tampered download is rejected
    tamper = true;
    Check(StartHarness() == 0, "Harness 9.0.0 ran the check against the tampered feed.");
    Dictionary<string, string> rejected = Fields(Blocks().Last());
    Check(rejected.GetValueOrDefault("check") == "UpdateAvailable" && rejected.GetValueOrDefault("available") == "9.0.1",
        "The stable 9.0.1 release is discovered; the 9.1.0-rc.1 prerelease and the 9.2.0 draft are ignored.");
    Check(rejected.GetValueOrDefault("offer") == "install" && rejected.GetValueOrDefault("download") == "download-hash-mismatch" &&
          !rejected.ContainsKey("launch") && rejected.GetValueOrDefault("updates-folder") == "",
        "A download with one altered byte fails SHA-256, is deleted, and nothing is launched.");
    Check(Registered("DisplayVersion") == "9.0.0", "After the rejected download the installation is still 9.0.0.");

    // ------------------------------------------------------------ phase 3: the genuine update installs in place
    tamper = false;
    int blocksBefore = Blocks().Length;
    Check(StartHarness() == 0, "Harness 9.0.0 verified the download and started the installer, then exited.");
    Dictionary<string, string> launched = Fields(Blocks()[blocksBefore]);
    Check(launched.GetValueOrDefault("download") == "verified" && launched.GetValueOrDefault("launch") == "started",
        "The signed manifest verified, the redirected download matched size and SHA-256, and the installer was started.");
    Check(launched.GetValueOrDefault("zone") == "internet", "The downloaded installer carried the Internet-zone mark (Mark of the Web).");
    if (!attended) Note("Unattended run: the harness removed the zone mark just before launch, so SmartScreen did not wait for a click.");
    bool relaunched = WaitFor(() => Blocks().Length >= blocksBefore + 2, 240);
    Check(relaunched, "The installer reopened DRIFTR after the upgrade (the [Run] entry with /DRIFTRRELAUNCH=1).");
    if (relaunched)
    {
        Dictionary<string, string> after = Fields(Blocks()[blocksBefore + 1]);
        Check(after.GetValueOrDefault("version") == "9.0.1" && after.GetValueOrDefault("args") == "--after-update" &&
              after.GetValueOrDefault("pending") == "Installed" && after.GetValueOrDefault("pending-from") == "9.0.0",
            "The reopened process is 9.0.1, started with --after-update, and reports the update as installed.");
        Check(after.GetValueOrDefault("pid") != launched.GetValueOrDefault("pid"), "The reopened DRIFTR is a new process.");
        Check(after.GetValueOrDefault("updates-folder") == "install-9.0.1.log",
            "After success the downloaded installer is removed; only the install log remains.");
        Check(string.Equals(Path.TrimEndingDirectorySeparator(after.GetValueOrDefault("base") ?? ""), installDir, StringComparison.OrdinalIgnoreCase),
            "The upgrade replaced the same installation folder (in place, no second copy).");
    }
    WaitFor(() => HarnessProcesses() == 0, 30);
    Check(Registered("DisplayVersion") == "9.0.1" &&
          FileVersionInfo.GetVersionInfo(Path.Combine(installDir, "DRIFTR.exe")).FileVersion == "9.0.1.0",
        "The registration and DRIFTR.exe now report 9.0.1.");
    Check(DataFingerprint() == dataBefore, "User data (synthetic sentinel and device identity file) is unchanged by the upgrade.");
    string installLog = Path.Combine(dataRoot, "Updates", "install-9.0.1.log");
    Check(File.Exists(installLog) && File.ReadAllText(installLog).Contains("Installation process succeeded", StringComparison.Ordinal),
        "The installer log records a successful installation.");
    Check(HarnessProcesses() == 0, "No duplicate DRIFTR process remains from the harness installation.");

    // ------------------------------------------------------------ phase 4: an interrupted update is reported
    string marker = Path.Combine(dataRoot, "Updates", "pending-update.json");
    File.WriteAllText(marker, JsonSerializer.Serialize(new { FromVersion = "9.0.1", ToVersion = "9.0.2", StartedAtUtc = DateTimeOffset.UtcNow, LogFileName = "install-9.0.2.log" }));
    int blocks = Blocks().Length;
    StartHarness();
    Dictionary<string, string> interrupted = Fields(Blocks()[blocks]);
    Check(interrupted.GetValueOrDefault("pending") == "NotInstalled" && interrupted.GetValueOrDefault("version") == "9.0.1" && !File.Exists(marker),
        "An update that did not finish (cancelled, failed or interrupted) is reported once at the next start.");
}
finally
{
    listener.Stop();
    // ------------------------------------------------------------ cleanup: uninstall the harness identity
    string uninstaller = Path.Combine(installDir, "unins000.exe");
    if (File.Exists(uninstaller))
        Check(Run(uninstaller, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART") == 0 && WaitFor(() => Registry.CurrentUser.OpenSubKey(e2eKey) is null, 30),
            "The harness installation uninstalls silently and its registration is removed.");
    Check(Snapshot() == before, "The real DRIFTR installation, its registration and its data folders are unchanged.");
    lock (served) Note($"Loopback requests served: {string.Join(", ", served.Distinct())}");
    log.Insert(0, $"DRIFTR updater end-to-end run {DateTimeOffset.UtcNow:O} ({(attended ? "attended" : "unattended")}) — {failures} failure(s)");
    File.WriteAllLines(report, log);
}
return failures == 0 ? 0 : 1;
