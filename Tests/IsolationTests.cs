using System.Text.RegularExpressions;
using PokeQuad.Config;
using PokeQuad.Services;

/// <summary>
/// Privacy and test-isolation regressions (Phase 4A hardening): the loopback-only home-page policy, the request
/// allow-list, isolated data folders, the probe network guard's fail-closed rule, and a source scan that keeps
/// every screen-copying API out of the application and the runtime probes. Pure logic and source text: no
/// window, WebView2, real profile or network.
/// </summary>
static class IsolationTests
{
    public static void Run(string root)
    {
        string pages = Path.Combine(root, "Diagnostics", "TestPages");
        Directory.CreateDirectory(pages);
        TestHomeUrlPolicy(pages);
        TestRequestAllowList(pages);
        TestIsolatedDirectories(root);
        TestProbeGuardFailsClosed();
        TestProbeSourcesStayIsolated();
        TestNoScreenCopyingApis();
    }

    static void TestHomeUrlPolicy(string pages)
    {
        string page = new Uri(Path.Combine(pages, "idle.html")).AbsoluteUri;
        Check(TestIsolationPolicy.ValidateHomeUrl("http://127.0.0.1:5123/main/", 5123, pages).Port == 5123,
            "The probe's own loopback server is an accepted home page.");
        Check(TestIsolationPolicy.ValidateHomeUrl(page, null, pages).IsFile,
            "A local test page under Diagnostics\\TestPages is an accepted home page.");
        string[] refused =
        [
            AppConfig.DefaultUrl,
            "https://example.com/",
            "http://localhost:5123/",
            "http://127.0.0.1/",
            "http://127.0.0.1:80/",
            "http://127.0.0.1:5124/",
            "https://127.0.0.1:5123/",
            "http://127.0.0.1.example.com:5123/",
            "http://user@127.0.0.1:5123/",
            "http://127.0.0.1:5123@example.com/",
            "http://[::1]:5123/",
            "file://server/share/idle.html",
            new Uri(Path.Combine(pages, "..", "outside.html")).AbsoluteUri,
            "file:///C:/Windows/win.ini",
            "javascript:alert(1)",
            "data:text/html,hi",
            "about:blank",
            "/relative/page.html",
            "",
            "   "
        ];
        foreach (string url in refused)
            Check(Throws(() => TestIsolationPolicy.ValidateHomeUrl(url, 5123, pages)),
                $"The probe home page refuses '{(url.Length == 0 ? "(empty)" : url.Trim().Length == 0 ? "(blank)" : url)}'.");
        Check(Throws(() => TestIsolationPolicy.ValidateHomeUrl(null, 5123, pages)), "A missing probe home page is refused.");
        Check(Throws(() => TestIsolationPolicy.ValidateHomeUrl("http://127.0.0.1:5123/", null, pages)),
            "A loopback home page without a known probe server port is refused (fail closed).");
        Check(Throws(() => TestIsolationPolicy.ValidateHomeUrl(page, null, null)),
            "A local page without an allowed test-page folder is refused (fail closed).");
    }

    static void TestRequestAllowList(string pages)
    {
        string page = new Uri(Path.Combine(pages, "navigation-b.html")).AbsoluteUri;
        Check(TestIsolationPolicy.IsAllowedRequest("about:blank", pages), "about:blank is allowed.");
        Check(TestIsolationPolicy.IsAllowedRequest("http://127.0.0.1:61234/alpha/", pages) &&
              TestIsolationPolicy.IsAllowedRequest("http://127.0.0.1:9/driftr-session-diagnostic-failure", pages),
            "Loopback HTTP on any explicit port is allowed.");
        Check(TestIsolationPolicy.IsAllowedRequest(page, pages), "A test page under Diagnostics\\TestPages is allowed.");
        string[] blocked =
        [
            AppConfig.DefaultUrl, AppConfig.DefaultLicensingApiUrl, AppConfig.UpdateReleasesApiUri.AbsoluteUri,
            "https://example.com/favicon.ico", "http://localhost:61234/", "http://127.0.0.1/", "https://127.0.0.1:61234/",
            "ws://127.0.0.1:61234/", "http://10.0.0.1:61234/", "http://127.0.0.1.example.com:61234/",
            "http://user@127.0.0.1:61234/", "file://server/share/page.html", "file:///C:/Windows/win.ini",
            new Uri(Path.Combine(pages, "..", "secret.html")).AbsoluteUri, "data:text/html,x", "javascript:void(0)",
            "edge://settings", "not a url", ""
        ];
        foreach (string url in blocked)
            Check(!TestIsolationPolicy.IsAllowedRequest(url, pages), $"The probe guard blocks '{(url.Length == 0 ? "(empty)" : url)}'.");
        Check(!TestIsolationPolicy.IsAllowedRequest(page, null), "Without an allowed test-page folder no local file is allowed.");
    }

    static void TestIsolatedDirectories(string root)
    {
        string run = Path.Combine(root, "Runs", "20260101-000000-probe");
        string realDriftr = Path.Combine(root, "LocalAppData", "DRIFTR");
        string realRyVex = Path.Combine(root, "LocalAppData", "RyVex");
        string[] real = [realDriftr, realRyVex];
        Check(TestIsolationPolicy.ValidateIsolatedDirectory(Path.Combine(run, "Data"), run, real).EndsWith("Data", StringComparison.Ordinal),
            "A data folder inside the run folder is accepted.");
        Check(Throws(() => TestIsolationPolicy.ValidateIsolatedDirectory(run, run, real)), "The run folder itself is not a data folder.");
        Check(Throws(() => TestIsolationPolicy.ValidateIsolatedDirectory(Path.Combine(root, "elsewhere"), run, real)),
            "A data folder outside the run folder is refused.");
        Check(Throws(() => TestIsolationPolicy.ValidateIsolatedDirectory(Path.Combine(run, "..", "sibling"), run, real)),
            "Path traversal out of the run folder is refused.");
        Check(Throws(() => TestIsolationPolicy.ValidateIsolatedDirectory(Path.Combine(realDriftr, "Profiles"), realDriftr, real)),
            "A folder inside the real DRIFTR data folder is refused.");
        Check(Throws(() => TestIsolationPolicy.ValidateIsolatedDirectory(Path.Combine(root, "LocalAppData"), root, real)),
            "A folder that contains a real data folder is refused.");
        Check(Throws(() => TestIsolationPolicy.ValidateIsolatedDirectory(@"\\server\share\Data", run, real)),
            "A network path is refused.");
        Check(Throws(() => TestIsolationPolicy.ValidateIsolatedDirectory("", run, real)), "A missing data folder is refused.");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Check(TestIsolationPolicy.RealDataRoots().SequenceEqual([Path.Combine(local, "DRIFTR"), Path.Combine(local, "RyVex")]),
            "The real data folders guarded by default are %LOCALAPPDATA%\\DRIFTR and %LOCALAPPDATA%\\RyVex.");
        Check(Throws(() => TestIsolationPolicy.ValidateIsolatedDirectory(Path.Combine(local, "DRIFTR", "Profiles"), Path.Combine(local, "DRIFTR"))),
            "By default the customer's own DRIFTR profile folder is refused.");
    }

    static void TestProbeGuardFailsClosed()
    {
        string? previous = Environment.GetEnvironmentVariable("DRIFTR_RUNTIME_PROBE");
        try
        {
            Environment.SetEnvironmentVariable("DRIFTR_RUNTIME_PROBE", null);
            Check(!TestIsolationGuard.IsActive && TestIsolationGuard.Allows(AppConfig.DefaultUrl),
                "The guard is inactive in the product and changes nothing there.");
            TestIsolationGuard.RequireForProbeProcess();
            Check(true, "A normal (non-probe) process starts browsers without the guard.");
            Environment.SetEnvironmentVariable("DRIFTR_RUNTIME_PROBE", "1");
            Check(Throws(TestIsolationGuard.RequireForProbeProcess),
                "A runtime-probe process without an active guard refuses to start a browser (fail closed, no diagnostics dependency).");
            // Activation is one-way for the process. This test process never creates a browser, so this is safe.
            TestIsolationGuard.Activate(url => TestIsolationPolicy.IsAllowedRequest(url, null));
            TestIsolationGuard.RequireForProbeProcess();
            Check(TestIsolationGuard.IsActive && !TestIsolationGuard.Allows(AppConfig.DefaultUrl) &&
                  TestIsolationGuard.Allows("http://127.0.0.1:5123/") && !TestIsolationGuard.Allows(null),
                "An active guard allows the probe's loopback pages and blocks the production game page.");
            Check(Throws(() => TestIsolationGuard.Activate(_ => true)), "An active guard cannot be replaced or loosened.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DRIFTR_RUNTIME_PROBE", previous);
        }
    }

    /// <summary>Every probe that builds the App or a browser passes the isolation gate; unsafe scenarios are refused.</summary>
    static void TestProbeSourcesStayIsolated()
    {
        string probeRoot = Path.Combine(SourceRoot(), "Diagnostics", "RuntimeProbe");
        string programPath = Path.Combine(probeRoot, "Program.cs");
        foreach (string file in Directory.GetFiles(probeRoot, "*.cs"))
        {
            string code = Code(File.ReadAllText(file));
            string name = Path.GetFileName(file);
            bool startsApp = code.Contains("new App()", StringComparison.Ordinal);
            bool startsBrowser = code.Contains("WebView2SessionBinding.EnsureAsync", StringComparison.Ordinal);
            if (startsApp)
                Check(code.Contains("ProbeIsolation.Prepare(", StringComparison.Ordinal) && code.Contains("ProbeIsolation.VerifyResolved(", StringComparison.Ordinal),
                    $"{name} validates its isolated configuration before and after creating the App.");
            if (startsBrowser)
                Check(code.Contains("ProbeIsolation.Prepare(", StringComparison.Ordinal),
                    $"{name} activates the network guard before starting browsers.");
            Check(!Regex.IsMatch(code, @"DRIFTR_MEMORY_DIAGNOSTICS_URL""\s*,\s*[^;]*DefaultUrl"),
                $"{name} never points a probe at the production home page.");
        }
        if (!File.Exists(programPath))
        {
            // Public source trees ship without the internal runtime probe; only its shared continuity criteria remain.
            Check(!Directory.GetFiles(probeRoot, "*.cs").Any(file => Code(File.ReadAllText(file)).Contains("new App()", StringComparison.Ordinal)),
                "Without the runtime probe entry point, no remaining probe source starts the App.");
            return;
        }
        string program = Code(File.ReadAllText(programPath));
        int refusal = program.IndexOf("--session-restart", StringComparison.Ordinal);
        int firstDispatch = program.IndexOf("--library-screenshots", StringComparison.Ordinal);
        Check(refusal >= 0 && refusal < firstDispatch && program.IndexOf("return 2;", refusal, StringComparison.Ordinal) < firstDispatch &&
              program.IndexOf("--diagnostics-off", StringComparison.Ordinal) < firstDispatch,
            "The probe refuses --session-restart and --diagnostics-off before anything starts.");
    }

    /// <summary>No source copies screen or desktop pixels; window capture lives only in SafeWindowCapture.</summary>
    static void TestNoScreenCopyingApis()
    {
        string root = SourceRoot();
        string[] forbidden = ["BitBlt", "StretchBlt", "CopyFromScreen", "GetWindowDC", "GetDC(IntPtr.Zero)", "GetDC(0)", "CreateDC(\"DISPLAY\"",
            "Graphics.FromHdc", "Screen.PrimaryScreen", "PrintScreen", "SendKeys"];
        var sources = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "Runs"))
            .Where(path => !path.EndsWith("IsolationTests.cs", StringComparison.Ordinal))
            .ToArray();
        Check(sources.Length > 50, "The source scan found the application, test and probe sources.");
        foreach (string api in forbidden)
        {
            string[] hits = sources.Where(path => Code(File.ReadAllText(path)).Contains(api, StringComparison.Ordinal))
                .Select(Path.GetFileName).ToArray()!;
            Check(hits.Length == 0, $"No source uses {api}{(hits.Length == 0 ? "" : " (found in " + string.Join(", ", hits) + ")")}.");
        }
        string[] printWindow = sources.Where(path => Code(File.ReadAllText(path)).Contains("PrintWindow(", StringComparison.Ordinal))
            .Select(Path.GetFileName).ToArray()!;
        string capturePath = Path.Combine(root, "Diagnostics", "RuntimeProbe", "SafeWindowCapture.cs");
        bool hasCapture = File.Exists(capturePath);
        Check(printWindow.SequenceEqual(hasCapture ? new[] { "SafeWindowCapture.cs" } : Array.Empty<string>()),
            "Window rendering for screenshots exists only in SafeWindowCapture (absent from public source trees).");
        if (!hasCapture)
            return;
        string capture = Code(File.ReadAllText(capturePath));
        Check(capture.Contains("IsOwnedByCurrentProcess(owner)", StringComparison.Ordinal) && capture.Contains("CreateCompatibleDC(IntPtr.Zero)", StringComparison.Ordinal) &&
              capture.Contains("throw new CaptureRefusedException(\"PrintWindow failed.\")", StringComparison.Ordinal),
            "SafeWindowCapture checks window ownership, draws into a memory bitmap only and fails closed.");
    }

    static string SourceRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "PokeQuad.csproj"))) return directory.FullName;
        throw new InvalidOperationException("FAIL: the source root (PokeQuad.csproj) was not found.");
    }

    /// <summary>Source text without comment lines, so documentation that names a forbidden API does not count.</summary>
    static string Code(string source) =>
        string.Join('\n', source.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (TestIsolationException) { return true; }
    }

    static bool Throws(Func<object?> action) => Throws(() => { action(); });

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
