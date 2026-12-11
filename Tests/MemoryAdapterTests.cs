using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using System.Windows;
using DriftrContinuity;
using PokeQuad.Presentation;
using PokeQuad.Resources;
using PokeQuad.Resources.Policy;
using PokeQuad.Sessions;
using PokeQuad.Workspaces;
using PokeQuad.Resources.Policy.Experimental;
#if DRIFTR_EXPERIMENTAL_CAPACITY
using PokeQuad;
using PokeQuad.Services;
#endif
using PolicyHarness = ResourcePolicyTests.Harness;
using PolicySession = ResourcePolicyTests.Session;
using Lab = ResourceHardeningTests.Lab;

/// <summary>
/// DRIFTR 2.0 Phase 5E.2: the experimental WebView2 memory-target adapter, its fail-closed authorization, the policy
/// service's actual lane, the R4 presentation notification, the production exclusion, the R10 build isolation and the
/// pre-registered continuity criteria. Nothing here creates a browser: the adapter runs against deterministic fakes.
/// </summary>
internal static class MemoryAdapterTests
{
    private static int _checks;
    private static TimeSpan Sec(double seconds) => TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

    internal static void Run()
    {
        UiLanguage original = UiText.Instance.Language;
        UiText.Instance.Language = UiLanguage.English;
        try
        {
            TestContinuityCriteria();
            TestPresentationNotification();
            TestBuildIsolation();
#if DRIFTR_EXPERIMENTAL_CAPACITY
            TestAuthorization();
#else
            TestProfileTreeAuthorization();
#endif
            TestAdapterChecks();
            TestAdapterWithEngine();
#if DRIFTR_EXPERIMENTAL_CAPACITY
            TestLiveLane();
            TestExperimentalSurface();
#else
            TestPublicLane();
            TestPublicSurface();
#endif
            Console.WriteLine($"Phase 5E.2 memory-target tests passed ({_checks} checks).");
        }
        finally
        {
            UiText.Instance.Language = original;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        _checks++;
        Console.WriteLine($"PASS: {message}");
    }

    // ------------------------------------------------------------------ continuity criteria (pure, both builds)

    /// <summary>A perfect matched trace: one step per second, prompt acknowledgements, 1 s heartbeats, 10 s fetches.</summary>
    private static ContinuityTrace Perfect(ContinuityCondition condition = ContinuityCondition.VisibleNormal, int seconds = 600,
        double ackLatency = 1, double clientRate = 1.0, long ticks = -1)
    {
        var steps = ImmutableArray.CreateBuilder<StepRecord>();
        for (long sequence = 1; sequence <= seconds; sequence++)
        {
            double sent = sequence * 1000.0;
            steps.Add(new StepRecord(sequence, sent, sent + ackLatency, 5000 + sent * clientRate + 0.5, sequence, sequence));
        }
        var beats = ImmutableArray.CreateBuilder<HeartbeatRecord>();
        for (long beat = 1; beat * 1000 - 500 <= seconds * 1000; beat++) beats.Add(new HeartbeatRecord(beat, beat * 1000 - 500));
        var fetches = ImmutableArray.CreateBuilder<FetchRecord>();
        for (int fetch = 10; fetch <= seconds; fetch += 10) fetches.Add(new FetchRecord(false, fetch * 1000.0, 5, true));
        return new ContinuityTrace("server-ws", condition, 0, seconds * 1000.0, steps.ToImmutable(), beats.ToImmutable(), fetches.ToImmutable(),
            [], 1, 1, 1, 0, true, true, 0, ticks < 0 ? seconds : ticks);
    }

    private static ContinuityTrace WithSteps(ContinuityTrace trace, Func<StepRecord, StepRecord?> change) =>
        trace with { Steps = [.. trace.Steps.Select(change).OfType<StepRecord>()] };

    private static bool? Criterion(ContinuityTrace trace, string id) =>
        ContinuityAnalyzer.Absolute(ContinuityAnalyzer.Measure(trace)).Single(result => result.Id == id).Passed;

    private static bool? Compared(ContinuityTrace normal, ContinuityTrace low, string id) =>
        ContinuityAnalyzer.Compare(ContinuityAnalyzer.Measure(normal), ContinuityAnalyzer.Measure(low)).Single(result => result.Id == id).Passed;

    private static void TestContinuityCriteria()
    {
        ContinuityTrace perfect = Perfect();
        ContinuityMetrics m = ContinuityAnalyzer.Measure(perfect);
        Check(ContinuityAnalyzer.Absolute(m).Where(result => result.Id != "C9").All(result => result.Passed == true) &&
              ContinuityAnalyzer.Absolute(m).Single(result => result.Id == "C9").Passed is null &&
              m is { StepsSent: 600, StepsLost: 0, Stalls: 0, ClientTicks: 600, DriftEvaluatedDirectly: true },
            "Continuity: a perfect 600 s trace passes C1, C2, C5, C7, C8, SP and CP; C9 is not applicable without a return to visibility (never counted as a pass).");

        // Delayed versus lost.
        // In-order delivery on one socket: a 2 s pause holds back steps 300 and 301, acknowledged together at 302 s.
        ContinuityTrace delayed = WithSteps(perfect, step => step.Sequence is 300 or 301 ? step with { AckMs = 302_000 + 0.5 } : step);
        ContinuityMetrics d = ContinuityAnalyzer.Measure(delayed);
        Check(d is { StepsDelayed: 2, StepsLost: 0, Stalls: 0, Reorders: 0 } && Criterion(delayed, "C2") == true && Criterion(delayed, "SP") == true,
            "Delayed is not lost: a 2 s pause delays two acknowledgements (> 1 s); C2 and server progress still pass (no 5 s stall).");
        ContinuityTrace lost = WithSteps(perfect, step => step.Sequence == 200 ? step with { AckMs = null, ClientPerfMs = null } : step);
        Check(ContinuityAnalyzer.Measure(lost).StepsLost == 1 && Criterion(lost, "C2") == false && Criterion(lost, "SP") == false,
            "Missing WebSocket message: a step never acknowledged is lost; C2 and server progress fail.");
        ContinuityTrace lateBeyondGrace = WithSteps(perfect, step => step.Sequence == 600 ? step with { AckMs = 600_000 + 31_000 } : step);
        Check(ContinuityAnalyzer.Measure(lateBeyondGrace).StepsLost == 1, "An acknowledgement later than the 30 s grace after the window counts as lost.");
        ContinuityTrace gap = WithSteps(perfect, step => step.Sequence == 400 ? null : step);
        Check(ContinuityAnalyzer.Measure(gap).SequenceGaps == 1 && Criterion(gap, "C2") == false, "A missing sequence number fails C2.");
        ContinuityTrace reordered = WithSteps(perfect, step => step.Sequence == 500 ? step with { AckMs = 501_000 + 5 } : step);
        Check(ContinuityAnalyzer.Measure(reordered).Reorders == 1 && Criterion(reordered, "C2") == false, "An acknowledgement overtaken by a later one fails C2.");
        Check(Criterion(perfect with { UnexpectedCloses = 1 }, "C2") == false, "An unexpected socket close fails C2.");

        // Connected but stalled: the socket stays open, nothing is lost, but the page processes nothing for 9 s.
        ContinuityTrace stalled = WithSteps(perfect, step => step.Sequence is >= 100 and <= 108 ? step with { AckMs = 109_000 + 0.5 } : step);
        ContinuityMetrics s = ContinuityAnalyzer.Measure(stalled);
        Check(s is { Stalls: 1, StepsLost: 0, Connections: 1, UnexpectedCloses: 0 } && s.LongestStallMs >= 9000 &&
              Criterion(stalled, "C2") == true && Criterion(stalled, "SP") == false,
            "Connected but stalled: one open connection, nothing lost, yet a 9 s stretch without processing fails server progress (a connected WebSocket is not enough).");
        ContinuityTrace shortStall = WithSteps(perfect, step => step.Sequence is >= 100 and <= 103 ? step with { AckMs = 104_000 + 0.5 } : step);
        Check(ContinuityAnalyzer.Measure(shortStall).Stalls == 0, "A 4 s delay is not a stall (the 5 s threshold is inclusive only from 5 s).");
        ContinuityTrace tailStall = WithSteps(perfect, step => step.Sequence >= 590 ? step with { AckMs = 630_000 } : step);
        Check(ContinuityAnalyzer.Measure(tailStall).Stalls == 1, "A stall running to the end of the window is detected.");

        // Client-side progress is independent of server progress.
        ContinuityTrace frozen = perfect with { ClientTicksAtStart = 10, ClientTicksAtEnd = 10 };
        Check(Criterion(frozen, "SP") == true && Criterion(frozen, "CP") == false,
            "Client progress: the server advanced and every message was processed, but the page's own timer did not: CP fails independently.");

        // C1, C7, C8, C9.
        Check(Criterion(perfect with { PageInstancesSeen = 2 }, "C1") == false && Criterion(perfect with { BrowserInstancesSeen = 2 }, "C1") == false,
            "C1: a reload (second page instance) or a replaced browser instance fails.");
        Check(Criterion(perfect with { Fetches = [.. perfect.Fetches, new FetchRecord(true, 50_000, 2500, true)] }, "C7") == false &&
              Criterion(perfect with { Fetches = [.. perfect.Fetches, new FetchRecord(true, 50_000, null, false)] }, "C7") == false &&
              Criterion(perfect with { Fetches = [] }, "C7") == false && Criterion(perfect with { Fetches = [.. perfect.Fetches, new FetchRecord(true, 50_000, 1999, true)] }, "C7") == true,
            "C7: a request over 2 s, a failed request or no request at all fails; 1.999 s passes.");
        Check(Criterion(perfect with { CookieConsistent = false }, "C8") == false && Criterion(perfect with { StorageMarkersIntact = false }, "C8") == false,
            "C8: a changed cookie or storage marker fails.");
        Check(Criterion(perfect with { Recoveries = [new VisibilityRecovery(1200)] }, "C9") == false &&
              Criterion(perfect with { Recoveries = [new VisibilityRecovery(800)] }, "C9") == true &&
              Criterion(perfect with { Recoveries = [new VisibilityRecovery(800)], Connections = 2 }, "C9") == false,
            "C9: first frame 1.2 s after becoming visible fails, 0.8 s passes; a reconnect fails.");

        // C5 drift, direct over 600 s.
        ContinuityTrace fast = Perfect(clientRate: 1.002);
        ContinuityTrace slightly = Perfect(clientRate: 1.001);
        Check(Criterion(fast, "C5") == false && Criterion(slightly, "C5") == true && ContinuityAnalyzer.Measure(fast).DriftEvaluatedDirectly,
            "C5: a page clock 0.2 % fast drifts ~1.2 s per 10 min (fails); 0.1 % (~0.6 s) passes; evaluated directly on 600 s spans.");
        Check(!ContinuityAnalyzer.Measure(Perfect(seconds: 300)).DriftEvaluatedDirectly,
            "C5: a window shorter than 600 s is reported as scaled, never as a direct 10-minute measurement.");

        // Matched comparisons C3, C4, C6.
        ContinuityTrace normal = Perfect(ContinuityCondition.BackgroundNormal);
        Check(Compared(normal, Perfect(ContinuityCondition.BackgroundLow, ackLatency: 301), "C3") == false &&
              Compared(normal, Perfect(ContinuityCondition.BackgroundLow, ackLatency: 200), "C3") == true,
            "C3: Low acknowledgement p95 300 ms above Normal fails; 199 ms above passes.");
        Check(Compared(normal, Perfect(ContinuityCondition.BackgroundLow, ticks: 569), "C4") == false &&
              Compared(normal, Perfect(ContinuityCondition.BackgroundLow, ticks: 570), "C4") == true,
            "C4: Low timer ticks at 94.8 % of Normal fail; 95.0 % pass.");
        ContinuityTrace gapLow = Perfect(ContinuityCondition.BackgroundLow) is var low1 ? low1 with { Heartbeats = [.. low1.Heartbeats.Where(beat => beat.ArrivalMs is < 100_000 or > 107_000)] } : low1;
        ContinuityTrace gapOk = Perfect(ContinuityCondition.BackgroundLow) is var low2 ? low2 with { Heartbeats = [.. low2.Heartbeats.Where(beat => beat.ArrivalMs is < 100_000 or > 105_000)] } : low2;
        Check(Compared(normal, gapLow, "C6") == false && Compared(normal, gapOk, "C6") == true,
            "C6: a Low heartbeat gap 7 s above Normal fails; 5 s above passes.");
        bool refused(Func<object> compare) { try { compare(); return false; } catch (ArgumentException) { return true; } }
        Check(refused(() => ContinuityAnalyzer.Compare(ContinuityAnalyzer.Measure(Perfect(ContinuityCondition.VisibleNormal)), ContinuityAnalyzer.Measure(Perfect(ContinuityCondition.BackgroundLow)))) &&
              refused(() => ContinuityAnalyzer.Compare(ContinuityAnalyzer.Measure(normal), ContinuityAnalyzer.Measure(Perfect(ContinuityCondition.BackgroundLow, seconds: 300)))) &&
              refused(() => ContinuityAnalyzer.Compare(ContinuityAnalyzer.Measure(normal), ContinuityAnalyzer.Measure(Perfect(ContinuityCondition.BackgroundLow) with { Workload = "timer-http" }))),
            "Comparisons only match A with B or C with D, the same workload and the same window length.");
        Check(ContinuityAnalyzer.Percentile(Enumerable.Range(1, 20).Select(value => (double)value).ToArray(), 0.95) == 19 &&
              ContinuityAnalyzer.Percentile(Enumerable.Range(1, 10).Select(value => (double)value).ToArray(), 0.5) == 5 &&
              ContinuityAnalyzer.Percentile([], 0.95) is null,
            "Percentiles are nearest-rank (p95 of 1..20 is 19; p50 of 1..10 is 5; empty is undefined).");
        Check(typeof(ContinuityThresholds).GetFields().All(field => field.IsLiteral) && ContinuityThresholds.AckP95MarginMs == 250 &&
              ContinuityThresholds.TimerRatio == 0.95 && ContinuityThresholds.DriftLimitMs == 1000 && ContinuityThresholds.HeartbeatMarginMs == 5000 &&
              ContinuityThresholds.FirstFrameLimitMs == 1000,
            "The pre-registered thresholds are compile-time constants (C3 250 ms, C4 95 %, C5 1 s / 10 min, C6 5 s, C9 1 s).");
    }

    // ------------------------------------------------------------------ R4 notification (production code, both builds)

    private static void TestPresentationNotification()
    {
        var services = new SessionServices(GameDefinition.FromAppConfig(), ProfileRegistry.CreateLegacy(),
            new SessionManager(ProfileRegistry.CreateLegacy(), 4, new DynamicSessionTests.ThreadBoundUi()),
            new BrowserEnvironmentPool<Microsoft.Web.WebView2.Core.CoreWebView2Environment>(new WebView2EnvironmentFactory()));
        bool poppedOut = false;
        var source = new SessionManagerPolicySource(services, _ => poppedOut, () => false);
        int raised = 0;
        source.Changed += (_, _) => raised++;
        poppedOut = true;
        source.NotifyPresentationChanged();
        Check(raised == 1, "R4: a pop-out (which changes no SessionManager presence) raises the policy source's change event synchronously.");
        source.Dispose();
        source.NotifyPresentationChanged();
        source.Changed += (_, _) => raised++;   // even a handler attached after Dispose is never called
        source.NotifyPresentationChanged();
        Check(raised == 1, "R4: after Dispose the notification raises nothing (not even for a handler attached afterwards).");
        string window = File.ReadAllText(Path.Combine(ResourcePolicyTests.SourceRoot(), "MainWindow.xaml.cs"));
        int detach = window.IndexOf("private void DetachAccount(", StringComparison.Ordinal);
        int add = window.IndexOf("_detachedWindows.Add(accountNumber, window);", detach, StringComparison.Ordinal);
        int notify = window.IndexOf("_policySource?.NotifyPresentationChanged();", add, StringComparison.Ordinal);
        int show = window.IndexOf("window.Show();", add, StringComparison.Ordinal);
        Check(detach > 0 && add > detach && notify > add && show > notify,
            "R4: DetachAccount records the pop-out and notifies the policy before the pop-out window is shown.");
        Check(System.Text.RegularExpressions.Regex.Matches(window, @"_policySource\?\.NotifyPresentationChanged\(\);").Count >= 4,
            "R4: placement changes, pop-out, dock and pop-out replacement all notify the policy.");
    }

    // ------------------------------------------------------------------ R10 build isolation (both builds)

    private static void TestBuildIsolation()
    {
        Assembly? entry = Assembly.GetEntryAssembly();
        string directory = AppContext.BaseDirectory;
        bool experimentalFolder = directory.Replace('\\', '/').Contains("-capacity/", StringComparison.OrdinalIgnoreCase);
#if DRIFTR_EXPERIMENTAL_CAPACITY
        const bool experimental = true;
#else
        const bool experimental = false;
#endif
        Check(entry?.GetName().Name == "DRIFTR.Tests" && File.Exists(Path.Combine(directory, "DRIFTR.Tests.dll")) &&
              !File.Exists(Path.Combine(directory, "DRIFTR.LiveProbe.dll")),
            "R10: the running entry point is DRIFTR.Tests, and its output folder holds no LiveProbe assembly.");
        Type[] productTypes = typeof(PolicyEngine).Assembly.GetTypes();
        bool productHasSynthetic = productTypes.Any(type => type.Name == "ExperimentalMemoryTargets");
        Check(experimentalFolder == experimental && productHasSynthetic == experimental && productTypes.Any(type => type.Name == "MemoryTargetAdapter"),
            $"R10: the test flavor, its output folder and the loaded DRIFTR.dll agree ({(experimental ? "experimental" : "production")}); the adapter exists in both (DRIFTR 2.1).");
        string root = ResourcePolicyTests.SourceRoot();
        string probe = File.ReadAllText(Path.Combine(root, "Tests", "DRIFTR.LiveProbe.csproj"));
        int props = probe.IndexOf("Sdk.props", StringComparison.Ordinal);
        Check(probe.IndexOf(@"<BaseIntermediateOutputPath>obj\LiveProbe\</BaseIntermediateOutputPath>", StringComparison.Ordinal) is > 0 and var obj && obj < props &&
              probe.IndexOf(@"<BaseOutputPath>bin\LiveProbe\</BaseOutputPath>", StringComparison.Ordinal) is > 0 and var bin && bin < props &&
              probe.Contains(@"obj\LiveProbe\$(Configuration)-capacity\", StringComparison.Ordinal) &&
              probe.Contains(@"bin\LiveProbe\$(Configuration)-capacity\", StringComparison.Ordinal),
            "R10: the LiveProbe project sets its own intermediate and output roots before the SDK props, and separate experimental folders.");
        Check(File.ReadAllText(Path.Combine(root, "Tests", "DRIFTR.Tests.csproj")).Contains("<Compile Remove=\"LiveRefreshProbe.cs\" />", StringComparison.Ordinal),
            "R10: the test project does not compile the LiveProbe entry point.");
    }


    private sealed class Names : IResourceDirectory
    {
        public string? AccountName(string profileId) => profileId == "acct-a" ? "Cinder" : null;
        public ResourceGameIdentity? Game(string gameId) => null;
        public int SessionLimit => 4;
        public int SavedAccounts => 1;
    }

#if DRIFTR_EXPERIMENTAL_CAPACITY
    // ------------------------------------------------------------------ authorization

    private static readonly string AuthBase = Path.Combine(Path.GetTempPath(), "driftr-5e2-authorization");
    private static readonly string DataRoot = Path.Combine(AuthBase, "Data");
    private const string Home = "http://127.0.0.1:5555/capacity.html?game=1";
    private const string Page = "http://127.0.0.1:5555/m/page?w=server-ws&t=acct01";

    private static ExperimentalMemoryTargetContext ValidContext() => new(ExperimentalMemoryTargets.AuthorizedValue, true, true, false, Home,
        DataRoot, Path.Combine(AuthBase, "LegacyData"), DataRoot, Path.Combine(AuthBase, "LegacyData"), [Path.Combine(AuthBase, "RealUserData", "DRIFTR")]);

    private static MemoryTargetAuthorization Authorization() => ExperimentalMemoryTargets.Resolve(ValidContext())!;

    private static void TestAuthorization()
    {
        static bool refused(ExperimentalMemoryTargetContext context)
        {
            try { ExperimentalMemoryTargets.Resolve(context); return false; }
            catch (TestIsolationException) { return true; }
        }
        ExperimentalMemoryTargetContext valid = ValidContext();
        Check(ExperimentalMemoryTargets.Resolve(valid with { Authorization = null }) is null,
            "Authorization: without the variable nothing is authorized (the adapter cannot be constructed).");
        Check(refused(valid with { Authorization = "1" }) && refused(valid with { Authorization = "Synthetic-Adapter-V1" }) &&
              refused(valid with { Authorization = "synthetic-adapter-v1 " }),
            "Authorization: any value other than exactly 'synthetic-adapter-v1' is refused.");
        Check(refused(valid with { IsRuntimeProbe = false }) && refused(valid with { GuardActive = false }) && refused(valid with { LiveLicensing = true }),
            "Authorization: refused outside a runtime probe, without the active isolation guard, or with live licensing.");
        Check(refused(valid with { HomeUrl = PokeQuad.Config.AppConfig.DefaultUrl }) && refused(valid with { HomeUrl = "https://example.invalid/" }) &&
              refused(valid with { HomeUrl = null }),
            "Authorization: refused unless the home page is a synthetic loopback page (never the real game).");
        Check(refused(valid with { ConfiguredDataRoot = null }) && refused(valid with { ConfiguredLegacyRoot = " " }) &&
              refused(valid with { DataDirectory = Path.Combine(AuthBase, "Other") }),
            "Authorization: refused without explicit synthetic folders, or when the resolved folder differs from the configured one.");
        Check(refused(valid with { RealDataRoots = [DataRoot] }) && refused(valid with { RealDataRoots = [AuthBase] }) &&
              refused(valid with { RealDataRoots = [Path.Combine(DataRoot, "Nested")] }) &&
              refused(valid with { RealDataRoots = [Path.Combine(AuthBase, "LegacyData")] }),
            "Authorization: refused when either folder equals, contains or lies inside a real data folder.");
        MemoryTargetAuthorization authorization = Authorization();
        Check(authorization.FixtureAuthority == "127.0.0.1:5555" && authorization.DataRoot == DataRoot,
            "Authorization: a valid isolated context yields the disposable root and the fixture origin.");
        string inside = Path.Combine(DataRoot, "Profiles", "acct01");
        Check(authorization.Covers(inside, Page), "Covers: a profile inside the disposable root on the fixture origin.");
        Check(!authorization.Covers(DataRoot, Page) && !authorization.Covers(Path.Combine(AuthBase, "Data2", "p"), Page) &&
              !authorization.Covers(Path.Combine(DataRoot, "..", "Data2", "p"), Page) && !authorization.Covers(null, Page) &&
              !authorization.Covers(Path.Combine(AuthBase, "RealUserData", "DRIFTR", "p"), Page),
            "Covers: not the root itself, not a sibling with the same prefix, not a path escaping with '..', not a missing or real profile.");
        Check(!authorization.Covers(inside, "http://127.0.0.1:5556/m/page") && !authorization.Covers(inside, PokeQuad.Config.AppConfig.DefaultUrl) &&
              !authorization.Covers(inside, "https://127.0.0.1:5555/m/page") && !authorization.Covers(inside, null) &&
              !authorization.Covers(inside, "about:blank"),
            "Covers: not another port, the real game, another scheme, a missing or a non-HTTP document.");
    }
#else
    // ------------------------------------------------------------------ DRIFTR 2.1 public authorization (profile tree)

    private static readonly string AuthBase = Path.Combine(Path.GetTempPath(), "driftr-21-authorization-" + Environment.ProcessId);
    private static readonly string DataRoot = Path.Combine(AuthBase, "Data");
    private static readonly string ProfilesRoot = Path.Combine(DataRoot, "Profiles");
    private const string Page = "https://example.invalid/game";

    private static IMemoryTargetAuthorization Authorization(Func<bool>? allowsLow = null) =>
        new ProfileTreeMemoryAuthorization(ProfilesRoot, allowsLow ?? (() => true));

    /// <summary>Fakes create their profile folder inside the test tree, as DRIFTR does before a browser starts.</summary>
    private static string? Ensure(string? path)
    {
        if (path is not null && path.StartsWith(ProfilesRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            Directory.CreateDirectory(path);
        return path;
    }

    private static void TestProfileTreeAuthorization()
    {
        string inside = Ensure(Path.Combine(ProfilesRoot, "acct01"))!;
        IMemoryTargetAuthorization authorization = Authorization();
        Check(authorization.AllowsLow && authorization.Covers(inside, Page) && authorization.Covers(inside, null) &&
              authorization.Covers(inside + Path.DirectorySeparatorChar, "about:blank"),
            "Profile tree: a profile folder inside DRIFTR's Profiles folder is covered, whatever page it shows.");
        Directory.CreateDirectory(Path.Combine(DataRoot, "Profiles2", "p"));
        Check(!authorization.Covers(ProfilesRoot, Page) && !authorization.Covers(Path.Combine(DataRoot, "Profiles2", "p"), Page) &&
              !authorization.Covers(Path.Combine(ProfilesRoot, "..", "Profiles2", "p"), Page) && !authorization.Covers(null, Page) &&
              !authorization.Covers(" ", Page) && !authorization.Covers(Path.Combine(ProfilesRoot, "missing"), Page) &&
              !authorization.Covers("C:" + Path.DirectorySeparatorChar + "Users" + Path.DirectorySeparatorChar + "x" + Path.DirectorySeparatorChar + "p", Page) &&
              !authorization.Covers("bad\0path", Page),
            "Profile tree: not the root itself, a sibling with the same prefix, an escape with '..', a missing, blank, foreign or malformed path.");
        string target = Path.Combine(AuthBase, "Elsewhere", "p");
        Directory.CreateDirectory(target);
        string junction = Path.Combine(ProfilesRoot, "linked");
        if (!Directory.Exists(junction))
        {
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in new[] { "/c", "mklink", "/J", junction, target }) start.ArgumentList.Add(argument);
            using var mklink = System.Diagnostics.Process.Start(start)!;
            mklink.WaitForExit();
        }
        Check(Directory.Exists(junction) && (new DirectoryInfo(junction).Attributes & FileAttributes.ReparsePoint) != 0 &&
              !authorization.Covers(junction, Page) && !authorization.Covers(Ensure(Path.Combine(junction, "nested")), Page),
            "Profile tree: a profile reached through a junction (reparse point) is never covered, nor anything below it.");
        bool consent = false;
        IMemoryTargetAuthorization gated = Authorization(() => consent);
        Check(!gated.AllowsLow && gated.Covers(inside, Page), "Profile tree: Low follows the opt-in delegate (off), coverage does not depend on it.");
        consent = true;
        Check(gated.AllowsLow, "Profile tree: the opt-in is re-read on every check (on).");
    }
#endif

    // ------------------------------------------------------------------ adapter against fakes (both builds)

    internal sealed class FakeBrowser : IMemoryTargetBrowser
    {
        public Func<Guid> Id = Guid.NewGuid;
        public Func<Guid?> Env = () => null;
        public Func<SessionState> StateOf = () => SessionState.Running;
        public Func<SessionPresence> PresenceOf = () => SessionPresence.Background;
        public Func<bool> PoppedOf = () => false;
        public Func<BrowserIdentity?> Live = () => null;
        public bool OnOwningThread { get; set; } = true;
#if DRIFTR_EXPERIMENTAL_CAPACITY
        public string? ProfilePath { get; set; } = Path.Combine(DataRoot, "Profiles", "acct01");
#else
        private string? _profilePath = Ensure(Path.Combine(DataRoot, "Profiles", "acct01"));
        public string? ProfilePath { get => _profilePath; set => _profilePath = Ensure(value); }
#endif
        public string? DocumentUrl { get; set; } = Page;
        public bool IsSuspended { get; set; }
        public MemoryTarget Actual = MemoryTarget.Normal;
        public int Writes, Reads;
        public Exception? WriteFault, NormalWriteFault, ReadFault;
        public bool IgnoreLow;

        public Guid SessionId => Id();
        public Guid? EnvironmentId => Env();
        public SessionState State => StateOf();
        public SessionPresence Presence => PresenceOf();
        public bool PoppedOut => PoppedOf();
        public BrowserIdentity? LiveBrowser() => Live();

        public MemoryTarget Read()
        {
            Reads++;
            if (ReadFault is not null) throw ReadFault;
            return Actual;
        }

        public void Write(MemoryTarget target)
        {
            Writes++;
            if (WriteFault is not null) throw WriteFault;
            if (target == MemoryTarget.Normal && NormalWriteFault is not null) throw NormalWriteFault;
            if (!(IgnoreLow && target == MemoryTarget.Low)) Actual = target;
        }

        /// <summary>A fake whose identity follows a policy harness session (so replacements and presence changes are live).</summary>
        public static FakeBrowser Of(PolicySession session) => new()
        {
            Id = () => session.Id, Env = () => session.Env, StateOf = () => session.State, PresenceOf = () => session.Presence,
            PoppedOf = () => session.PoppedOut, Live = () => session.Browser,
            ProfilePath = Path.Combine(DataRoot, "Profiles", session.Profile)
        };
    }

    internal sealed class FakeDirectory : IMemoryTargetDirectory
    {
        public readonly Dictionary<string, FakeBrowser> Browsers = new(StringComparer.Ordinal);
        public bool Throws;
        public IMemoryTargetBrowser? Find(string profileId) =>
            Throws ? throw new InvalidOperationException("directory") : Browsers.GetValueOrDefault(profileId);
    }

    private static long _commandId;

    private static PolicyCommand Command(string profile, FakeBrowser browser, MemoryTarget target, long epoch = 0, bool safety = false) =>
        new(++_commandId, epoch, 1, profile, browser.SessionId, browser.EnvironmentId ?? Guid.Empty, browser.LiveBrowser() ?? default, target,
            target == MemoryTarget.Low ? PolicyReason.BackgroundDwellElapsed : PolicyReason.SessionVisible, safety, TimeSpan.Zero);

    private static (MemoryTargetAdapter Adapter, FakeDirectory Directory, FakeBrowser Browser) Fixture(long epoch = 0, bool allowsLow = true)
    {
        var directory = new FakeDirectory();
        Guid id = Guid.NewGuid(), env = Guid.NewGuid();
        var browser = new FakeBrowser { Id = () => id, Env = () => env, Live = () => new BrowserIdentity(4242, 133_000_000_000_000_000) };
        directory.Browsers["acct01"] = browser;
        long current = epoch;
#if DRIFTR_EXPERIMENTAL_CAPACITY
        var adapter = new MemoryTargetAdapter(Authorization(), directory, () => current, () => TimeSpan.Zero);
#else
        var adapter = new MemoryTargetAdapter(Authorization(() => allowsLow), directory, () => current, () => TimeSpan.Zero);
#endif
        return (adapter, directory, browser);
    }

    private static void TestAdapterChecks()
    {
        ConstructorInfo[] constructors = typeof(MemoryTargetAdapter).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Type[] authorizations = typeof(PolicyEngine).Assembly.GetTypes()
            .Where(type => typeof(IMemoryTargetAuthorization).IsAssignableFrom(type) && type is { IsInterface: false, IsAbstract: false }).ToArray();
        Check(constructors.Length == 1 && !constructors[0].IsPublic && constructors[0].GetParameters()[0].ParameterType == typeof(IMemoryTargetAuthorization) &&
              authorizations.All(type => type.GetConstructors(BindingFlags.Instance | BindingFlags.Public).Length == 0 || !type.IsPublic),
            "The adapter has one non-public constructor, and no authorization can be created from outside DRIFTR.");
#if DRIFTR_EXPERIMENTAL_CAPACITY
        Check(authorizations.Select(type => type.Name).Order().SequenceEqual(["MemoryTargetAuthorization", "ProfileTreeMemoryAuthorization"]),
            "Experimental build: the synthetic and the public profile-tree authorizations, nothing else.");
#else
        Check(authorizations.Select(type => type.Name).SequenceEqual(["ProfileTreeMemoryAuthorization"]),
            "Public build: the profile-tree authorization is the only one (no synthetic or private authorization ships).");
#endif

        var (adapter, directory, browser) = Fixture();
        PolicyAck low = adapter.Execute(Command("acct01", browser, MemoryTarget.Low))!;
        Check(low.Outcome == PolicyOutcome.Applied && low.FailureType is null && browser is { Actual: MemoryTarget.Low, Writes: 1, Reads: 1 } &&
              adapter.LowApplied == 1 && adapter.LastReadBack("acct01") == MemoryTarget.Low && adapter.Records[^1].ReadBack == MemoryTarget.Low,
            "Adapter: a verified Low is written once, read back once, and acknowledged Applied only because the read-back says Low.");
        PolicyAck normal = adapter.Execute(Command("acct01", browser, MemoryTarget.Normal, safety: true))!;
        Check(normal.Outcome == PolicyOutcome.Applied && browser.Actual == MemoryTarget.Normal && adapter.NormalApplied == 1,
            "Adapter: Normal is written and confirmed by read-back.");

        // Refusals: nothing is written.
        (PolicyOutcome Outcome, string? Type, int Writes) Run(Action<FakeBrowser, FakeDirectory> arrange, MemoryTarget target = MemoryTarget.Low, long epoch = 0, long current = 0)
        {
            var (a, d, b) = Fixture(current);
            PolicyCommand command = Command("acct01", b, target, epoch);
            arrange(b, d);
            PolicyAck ack = a.Execute(command)!;
            return (ack.Outcome, ack.FailureType, b.Writes);
        }
        Check(Run((b, d) => d.Browsers.Clear()) is (PolicyOutcome.Stale, "SessionNotFound", 0),
            "Adapter: no live session for the profile: Stale (SessionNotFound), nothing written.");
        Check(Run((b, _) => b.OnOwningThread = false) is (PolicyOutcome.Failed, "WrongThread", 0),
            "Adapter: off the browser's dispatcher thread: Failed (WrongThread), nothing written.");
        Guid other = Guid.NewGuid();
        Check(Run((b, _) => b.Id = () => other) is (PolicyOutcome.Stale, "Generation", 0) &&
              Run((b, _) => b.Env = () => other) is (PolicyOutcome.Stale, "Generation", 0) &&
              Run((b, _) => b.Id = () => other, MemoryTarget.Normal) is (PolicyOutcome.Stale, "Generation", 0),
            "Adapter: another session generation or environment (replacement, Retry): Stale (Generation), nothing written, Low or Normal.");
        Check(Run((b, _) => b.StateOf = () => SessionState.Stopping) is (PolicyOutcome.Stale, "NotRunning", 0) &&
              Run((b, _) => b.StateOf = () => SessionState.Faulted, MemoryTarget.Normal) is (PolicyOutcome.Stale, "NotRunning", 0),
            "Adapter: a stopping or faulted session: Stale (NotRunning), nothing written.");
#if DRIFTR_EXPERIMENTAL_CAPACITY
        Check(Run((b, _) => b.ProfilePath = Path.Combine(AuthBase, "RealUserData", "DRIFTR", "p")) is (PolicyOutcome.Stale, "OutsideSyntheticFixture", 0) &&
              Run((b, _) => b.DocumentUrl = PokeQuad.Config.AppConfig.DefaultUrl) is (PolicyOutcome.Stale, "OutsideSyntheticFixture", 0) &&
              Run((b, _) => b.DocumentUrl = null, MemoryTarget.Normal) is (PolicyOutcome.Stale, "OutsideSyntheticFixture", 0),
            "Adapter: a profile outside the disposable root or a page off the fixture origin: Stale (OutsideSyntheticFixture), nothing written.");
#else
        Check(Run((b, _) => b.ProfilePath = Path.Combine(AuthBase, "RealUserData", "DRIFTR", "p")) is (PolicyOutcome.Stale, "OutsideSyntheticFixture", 0) &&
              Run((b, _) => b.ProfilePath = null, MemoryTarget.Normal) is (PolicyOutcome.Stale, "OutsideSyntheticFixture", 0) &&
              Run((b, _) => b.DocumentUrl = PokeQuad.Config.AppConfig.DefaultUrl) is (PolicyOutcome.Applied, null, 1),
            "Adapter: a profile outside DRIFTR's profile tree is refused (Low or Normal), nothing written; the page shown does not matter.");
        var (gated, _, gatedBrowser) = Fixture(allowsLow: false);
        Check(gated.Execute(Command("acct01", gatedBrowser, MemoryTarget.Low))! is { Outcome: PolicyOutcome.Stale, FailureType: "Disarmed" } &&
              gatedBrowser.Writes == 0 && gated.Execute(Command("acct01", gatedBrowser, MemoryTarget.Normal))!.Outcome == PolicyOutcome.Applied,
            "Adapter without opt-in (authorization refuses Low): every Low is refused before any lookup; Normal is still written.");
#endif
        Check(Run((b, _) => b.Live = () => new BrowserIdentity(4242, 1)) is (PolicyOutcome.Stale, "BrowserInstance", 0) &&
              Run((b, _) => b.Live = () => null) is (PolicyOutcome.Stale, "BrowserInstance", 0),
            "Adapter: a reused PID (different creation time) or an exited browser: Stale (BrowserInstance), nothing written.");
        Check(Run((_, _) => { }, epoch: 3, current: 4) is (PolicyOutcome.Stale, "Epoch", 0) &&
              Run((_, _) => { }, MemoryTarget.Normal, epoch: 3, current: 4) is (PolicyOutcome.Applied, null, 1),
            "Adapter: a Low from an earlier mode epoch is refused (Stale, Epoch); a Normal is never refused for its epoch.");
        Check(Run((b, _) => b.PresenceOf = () => SessionPresence.Visible) is (PolicyOutcome.Stale, "Visible", 0) &&
              Run((b, _) => b.PoppedOf = () => true) is (PolicyOutcome.Stale, "Visible", 0) &&
              Run((b, _) => b.PresenceOf = () => SessionPresence.Visible, MemoryTarget.Normal) is (PolicyOutcome.Applied, null, 1),
            "Adapter: a Low for a session visible or popped out now is refused at write time; Normal for a visible session is applied (safety).");
        Check(Run((b, _) => b.IsSuspended = true) is (PolicyOutcome.Suspended, "Suspended", 0),
            "Adapter: a suspended browser is never written (a write while suspended would be ignored).");

        // Failures after the write: never Applied.
        Check(Run((b, _) => b.WriteFault = new MemoryTargetUnsupportedException()) is (PolicyOutcome.Unsupported, "Unsupported", 1) &&
              Run((b, _) => b.ReadFault = new MemoryTargetUnsupportedException()) is (PolicyOutcome.Unsupported, "Unsupported", 1),
            "Adapter: a runtime without the interface (setter or getter) is reported Unsupported.");
        Check(Run((b, _) => b.WriteFault = new InvalidOperationException("closed")) is (PolicyOutcome.Failed, "SetterFailed", 1) &&
              Run((b, _) => b.WriteFault = new System.Runtime.InteropServices.COMException("gone")) is (PolicyOutcome.Failed, "SetterFailed", 1),
            "Adapter: a throwing setter (browser exited during execution) is Failed (SetterFailed), never Applied.");
        Check(Run((b, _) => b.ReadFault = new InvalidOperationException("read")) is (PolicyOutcome.Failed, "ReadbackFailed", 1),
            "Adapter: a successful setter whose read-back fails is Failed (ReadbackFailed): the target cannot be confirmed.");
        Check(Run((b, _) => b.IgnoreLow = true) is (PolicyOutcome.Failed, "ReadbackMismatch", 1),
            "Adapter: a setter that returns but leaves the target unchanged is Failed (ReadbackMismatch), never Applied.");

        // Emergency disarm: Low refused, Normal still allowed.
        var (disarmed, _, b2) = Fixture();
        disarmed.Disarm();
        Check(disarmed.Execute(Command("acct01", b2, MemoryTarget.Low))! is { Outcome: PolicyOutcome.Stale, FailureType: "Disarmed" } && b2.Writes == 0 &&
              disarmed.Execute(Command("acct01", b2, MemoryTarget.Normal))!.Outcome == PolicyOutcome.Applied && !disarmed.Armed,
            "Adapter disarmed (emergency disable or shutdown): every Low is refused before any lookup; Normal (the safe direction) still works.");

        // Bounded record, ordinals and codes only.
        var (bounded, _, b3) = Fixture();
        for (int index = 0; index < 300; index++) bounded.Execute(Command("acct01", b3, index % 2 == 0 ? MemoryTarget.Low : MemoryTarget.Normal));
        Check(bounded.Records.Count == MemoryTargetAdapter.RecordCapacity && bounded.Records[^1].Sequence == 300 && b3.Writes == 300 &&
              typeof(AdapterRecord).GetProperties().All(property => property.PropertyType != typeof(string)),
            "Adapter: the execution record is bounded (128, newest kept) and holds no string (no URL, path or profile).");
        Check(typeof(MemoryTargetAdapter).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                  .All(field => !field.FieldType.FullName!.StartsWith("Microsoft.Web.WebView2", StringComparison.Ordinal)),
            "Adapter: it holds no WebView2 object (the live browser is resolved for each command).");
    }

    // ------------------------------------------------------------------ adapter driven by the engine

    private static (PolicyHarness H, MemoryTargetAdapter A, FakeDirectory D) Engine(PolicyMode mode, params string[] profiles)
    {
        var h = new PolicyHarness(mode, PolicyExecution.Adapter);
        var directory = new FakeDirectory();
        foreach (string profile in profiles)
        {
            PolicySession session = h.Add(profile);
            directory.Browsers[profile] = FakeBrowser.Of(session);
        }
        var adapter = new MemoryTargetAdapter(Authorization(), directory, () => h.Engine.ModeEpoch, () => h.Now);
        h.Adapter = command => adapter.Execute(command);
        h.Lifecycle();
        h.Sample();
        return (h, adapter, directory);
    }

    private static void TestAdapterWithEngine()
    {
        // Conservative end to end: Applied only after read-back.
        var (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1");
        PolicySession s = h.Sessions[0];
        h.RunUntil(Sec(30));
        Check(d.Browsers["acct-1"].Actual == MemoryTarget.Low && h.View(s) is { Confirmed: MemoryTarget.Low, ConfirmedBy: TargetConfirmation.Applied } &&
              h.Engine.View().Counters.Applied == 1 && h.Engine.View().Counters.Simulated == 0,
            "Engine + adapter: after the 30 s dwell the browser is at Low and the engine records it as Applied (confirmed), never Simulated.");

        // Visibility race: visible in the live session layer before the engine has seen the event.
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1");
        s = h.Sessions[0];
        d.Browsers["acct-1"].PresenceOf = () => SessionPresence.Visible;
        h.RunUntil(Sec(30));
        Check(d.Browsers["acct-1"] is { Actual: MemoryTarget.Normal, Writes: 0 } && adapter.Records.Any(record => record.Refusal == AdapterRefusal.Visible) &&
              h.View(s).ConfirmedBy != TargetConfirmation.Applied,
            "Stale Low rejection: a session that became visible after the decision is never written; the Low is acknowledged Stale (Visible).");
        s.Presence = SessionPresence.Visible;
        long lows = h.Engine.View().Counters.LowCommands;
        h.Lifecycle();
        h.RunUntil(Sec(120));
        Check(h.Engine.View().Counters.LowCommands == lows && d.Browsers["acct-1"].Writes == 0,
            "Once the presence event arrives, no further Low is proposed for the visible session.");

        // Pop-out race (protected even when the pop-out is minimized: the adapter sees PoppedOut).
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1");
        d.Browsers["acct-1"].PoppedOf = () => true;
        h.RunUntil(Sec(30));
        Check(d.Browsers["acct-1"] is { Actual: MemoryTarget.Normal, Writes: 0 } && adapter.Records.Single().Refusal == AdapterRefusal.Visible,
            "Pop-out race: a session popped out after the decision is never lowered (the adapter re-checks the pop-out state at write time).");

        // Visibility change during execution: the safety restore is immediate and bypasses the Low cooldown.
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1");
        s = h.Sessions[0];
        h.RunUntil(Sec(30));
        h.Now = Sec(31);
        s.Presence = SessionPresence.Visible;
        ImmutableArray<PolicyCommand> restore = h.Lifecycle();
        Check(restore.Length == 1 && restore[0] is { Target: MemoryTarget.Normal, Safety: true } && d.Browsers["acct-1"].Actual == MemoryTarget.Normal &&
              h.View(s) is { Confirmed: MemoryTarget.Normal, ConfirmedBy: TargetConfirmation.Applied } && adapter.Records[^1].Outcome == PolicyOutcome.Applied,
            "Visible again 1 s after a Low (inside the 60 s cooldown): Normal is requested on the presence event and confirmed by read-back at once.");

        // Minimizing DRIFTR grants nothing.
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1");
        h.Sessions[0].Presence = SessionPresence.Visible;
        h.Minimized = true;
        h.Lifecycle();
        h.RunUntil(Sec(300));
        Check(d.Browsers["acct-1"].Writes == 0 && adapter.Records.Count == 0, "Minimized application: a visible session never reaches the adapter with a Low.");

        // Mode change while a Low is outstanding: the old command is invalid by epoch; Retry cannot reuse it.
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1");
        s = h.Sessions[0];
        var held = new List<PolicyCommand>();
        h.Adapter = command => { held.Add(command); return null; };
        h.RunUntil(Sec(30));
        PolicyCommand oldLow = held.Single(command => command.Target == MemoryTarget.Low);
        h.Mode = PolicyMode.Performance;
        h.Step(PolicyEventKind.Configuration);
        PolicyAck refusedLow = adapter.Execute(oldLow)!;
        Check(refusedLow is { Outcome: PolicyOutcome.Stale, FailureType: "Epoch" } && d.Browsers["acct-1"].Writes == 0 && oldLow.ModeEpoch < h.Engine.ModeEpoch,
            "Mode change: a Low decided before the change is refused by epoch when it reaches the adapter (a queued Low is invalidated).");
        h.Acknowledge(oldLow, refusedLow.Outcome, refusedLow.FailureType);
        PolicyAck replay = adapter.Execute(oldLow)!;
        Check(replay.Outcome == PolicyOutcome.Stale && d.Browsers["acct-1"].Writes == 0,
            "Retry cannot use an old command: replaying the same Low later is refused again; nothing was written.");

        // Replacement: generation and browser instance.
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1");
        s = h.Sessions[0];
        held.Clear();
        h.Adapter = command => { held.Add(command); return null; };
        h.RunUntil(Sec(30));
        PolicyCommand pendingLow = held.Single();
        s.Id = Guid.NewGuid();
        h.NewBrowser(s);
        Check(adapter.Execute(pendingLow)! is { Outcome: PolicyOutcome.Stale, FailureType: "Generation" } && d.Browsers["acct-1"].Writes == 0,
            "Replacement (Retry) while a Low was outstanding: the new generation is never written with the old command.");
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1");
        s = h.Sessions[0];
        held.Clear();
        h.Adapter = command => { held.Add(command); return null; };
        h.RunUntil(Sec(30));
        h.NewBrowser(s);
        Check(adapter.Execute(held.Single())! is { Outcome: PolicyOutcome.Stale, FailureType: "BrowserInstance" } && d.Browsers["acct-1"].Writes == 0,
            "Browser replaced inside the same session: the command for the old instance is refused.");

        // Missing acknowledgement: never treated as applied.
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1");
        s = h.Sessions[0];
        h.Adapter = _ => null;
        h.RunUntil(Sec(90));
        Check(h.Engine.View().Counters.Timeouts >= 1 && h.View(s).ConfirmedBy != TargetConfirmation.Applied && h.View(s).Confirmed != MemoryTarget.Low,
            "Missing acknowledgement: the engine times the command out and never reports it as applied.");

        // Out-of-order acknowledgements across two sessions.
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1", "acct-2");
        held.Clear();
        h.Adapter = command => { held.Add(command); return null; };
        h.RunUntil(Sec(36));
        PolicyCommand[] twoLows = held.Where(command => command.Target == MemoryTarget.Low).ToArray();
        PolicyAck second = adapter.Execute(twoLows[1])!, first = adapter.Execute(twoLows[0])!;
        h.Acknowledge(twoLows[1], second.Outcome, second.FailureType);
        h.Acknowledge(twoLows[0], first.Outcome, first.FailureType);
        Check(twoLows.Length == 2 && h.Sessions.All(session => h.View(session) is { Confirmed: MemoryTarget.Low, ConfirmedBy: TargetConfirmation.Applied }) &&
              d.Browsers.Values.All(browser => browser.Actual == MemoryTarget.Low),
            "Out-of-order acknowledgements: each Applied is matched to its own command; both sessions end confirmed at Low.");

        // Unsupported runtime: no further Low ever reaches the adapter.
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1", "acct-2");
        foreach (FakeBrowser browser in d.Browsers.Values) browser.WriteFault = new MemoryTargetUnsupportedException();
        h.RunUntil(Sec(600));
        Check(h.Engine.View().ApiUnsupported && adapter.Records.Count == 1 && d.Browsers.Values.Sum(browser => browser.Writes) == 1,
            "Unsupported runtime: after the first Unsupported acknowledgement the engine proposes no Low for any session (one attempt in 10 min).");

        // Repeated Low failures: back-off, then lockout; the adapter never retries on its own.
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1", "acct-2", "acct-3");
        foreach (FakeBrowser browser in d.Browsers.Values) browser.IgnoreLow = true;
        h.RunUntil(Sec(120));
        Check(h.Engine.View().LockedOut && adapter.Records.Count(record => record.Refusal == AdapterRefusal.ReadbackMismatch) == 3 &&
              d.Browsers.Values.All(browser => browser is { Writes: 1, Reads: 1, Actual: MemoryTarget.Normal }) && h.Engine.View().Counters.Applied == 0,
            "Three ignored Low writes (read-back mismatch): three Failed acknowledgements, one write and one read each (no adapter retry), and the engine locks out.");
        h.RunUntil(Sec(900));
        Check(adapter.Records.Count(record => record.Requested == MemoryTarget.Low) == 3, "Locked out: no further Low for the rest of the run.");

        // Failed Normal: unresolved, never claimed; the engine (not the adapter) retries on its schedule.
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1");
        s = h.Sessions[0];
        FakeBrowser fb = d.Browsers["acct-1"];
        h.RunUntil(Sec(30));
        fb.NormalWriteFault = new InvalidOperationException("restore");
        h.Now = Sec(31);
        s.Presence = SessionPresence.Visible;
        h.Lifecycle();
        Check(h.View(s) is { RestoreUnresolved: true, Confirmed: null, ConfirmedBy: TargetConfirmation.Unresolved } && fb is { Actual: MemoryTarget.Low, Writes: 2 },
            "Failed Normal: the restoration is unresolved (target unknown), never reported as restored; the adapter wrote once and did not retry.");
        fb.NormalWriteFault = null;
        h.RunUntil(Sec(36.5), interval: 0.5, samples: false);
        Check(h.View(s) is { RestoreUnresolved: false, Confirmed: MemoryTarget.Normal, ConfirmedBy: TargetConfirmation.Applied } && fb is { Actual: MemoryTarget.Normal, Writes: 3 },
            "The engine's scheduled restore retry (5 s) is a new command; it is confirmed by read-back.");

        // Shutdown: nothing is emitted afterwards.
        (h, adapter, d) = Engine(PolicyMode.Conservative, "acct-1");
        h.RunUntil(Sec(30));
        int writes = d.Browsers["acct-1"].Writes;
        h.Step(PolicyEventKind.Shutdown);
        h.Sessions[0].Presence = SessionPresence.Visible;
        h.Lifecycle();
        Check(h.Engine.IsShutDown && d.Browsers["acct-1"].Writes == writes, "Shutdown: the engine emits nothing more (browsers are about to exit; nothing is restored or reloaded).");
    }

#if DRIFTR_EXPERIMENTAL_CAPACITY
    // ------------------------------------------------------------------ the service's actual lane (experimental fixture)

    private static (Lab Lab, ResourcePolicyTests.FakeFeed Feed, ResourcePolicyTests.FakeSessions Sessions, ResourcePolicyTests.FakeClock Clock,
        ResourcePolicyService Service, ExperimentalPolicyLane Lane, FakeDirectory Directory) LiveFixture(PolicyMode mode)
    {
        var (lab, feed, sessions, clock, service) = ResourcePolicyTests.ServiceFixture();
        service.Start();
        lab.At = ResourceHardeningTests.Epoch;
        ResourceSnapshot first = lab.Sampler.Sample();
        BrowserIdentity identity = PolicyObservations.FromSnapshot(first, ResourcePolicyParameters.Default).Sessions.Values.Single().Browser!.Value;
        PolicySessionFact fact = sessions.Facts[0];
        var directory = new FakeDirectory();
        directory.Browsers[fact.ProfileId] = new FakeBrowser
        {
            Id = () => sessions.Facts[0].SessionId, Env = () => sessions.Facts[0].EnvironmentId, PresenceOf = () => sessions.Facts[0].Presence,
            PoppedOf = () => sessions.Facts[0].PoppedOut, StateOf = () => sessions.Facts[0].State, Live = () => identity
        };
        ExperimentalPolicyLane lane = service.ArmExperimentalAdapter(engine => new MemoryTargetAdapter(Authorization(), directory, () => engine.ModeEpoch, () => clock.Now), mode);
        feed.Publish(first);
        return (lab, feed, sessions, clock, service, lane, directory);
    }

    private static void Advance(Lab lab, ResourcePolicyTests.FakeFeed feed, ResourcePolicyTests.FakeClock clock, int from, int to)
    {
        for (int second = from; second <= to; second += 5)
        {
            clock.Now = Sec(second);
            lab.At = ResourceHardeningTests.Epoch + TimeSpan.FromSeconds(second);
            feed.Tick();
            feed.Publish(lab.Sampler.Sample());
        }
    }

    private static void TestLiveLane()
    {
        var (lab, feed, sessions, clock, service, lane, directory) = LiveFixture(PolicyMode.Conservative);
        FakeBrowser browser = directory.Browsers.Values.Single();
        bool armedTwice;
        try { service.ArmExperimentalAdapter(engine => new MemoryTargetAdapter(Authorization(), directory, () => engine.ModeEpoch, () => clock.Now), PolicyMode.Balanced); armedTwice = true; }
        catch (InvalidOperationException) { armedTwice = false; }
        Check(!armedTwice && service.LiveLane == lane && lane.Engine.Execution == PolicyExecution.Adapter &&
              service.Lanes.Count == 3 && service.Lanes.All(shadow => shadow.Engine.Execution == PolicyExecution.Shadow && shadow.Sink is ShadowPolicySink),
            "Live lane: armed once (a second arming is refused); the three shadow lanes are unchanged and remain shadow-only.");
        Advance(lab, feed, clock, 5, 60);
        Check(browser.Actual == MemoryTarget.Low && lane.Adapter.LowApplied == 1 &&
              lane.Transitions.Single() is { Requested: MemoryTarget.Low, Outcome: PolicyOutcome.Applied, Safety: false } &&
              service.Lanes[2].Engine.View().Counters.Applied == 0 && service.Lanes[2].Sink.LowRecorded == 1,
            "Live lane (Conservative): one Low applied and confirmed; the Conservative shadow lane still only simulates its own Low.");

        // Safety restore on the session event, inside the Low cooldown, with its latency recorded.
        sessions.Facts[0] = sessions.Facts[0] with { Presence = SessionPresence.Visible };
        clock.Now = Sec(61);
        sessions.Raise();
        ActualTransition restore = lane.Transitions[^1];
        Check(browser.Actual == MemoryTarget.Normal && restore is { Requested: MemoryTarget.Normal, Safety: true, Trigger: PolicyEventKind.Lifecycle, Outcome: PolicyOutcome.Applied } &&
              restore.EventToConfirmedMicroseconds > 0 && restore.EventToConfirmedMicroseconds >= restore.ExecuteMicroseconds,
            $"Live lane: visible again → Normal confirmed in the same evaluation ({restore.EventToConfirmedMicroseconds:0.0} µs event to confirmation; requested and confirmed are recorded separately).");

        // Mode change restores at once; Performance never lowers.
        sessions.Facts[0] = sessions.Facts[0] with { Presence = SessionPresence.Background };
        clock.Now = Sec(62);
        sessions.Raise();
        Advance(lab, feed, clock, 65, 130);
        Check(browser.Actual == MemoryTarget.Low, "Live lane: back in the background, Low again after the dwell and cooldown.");
        clock.Now = Sec(131);
        service.SetLiveMode(PolicyMode.Performance);
        Check(browser.Actual == MemoryTarget.Normal && lane.Transitions[^1] is { Safety: true, Trigger: PolicyEventKind.Configuration },
            "Live lane: switching to Performance restores Normal at once (safety, configuration event).");
        long lowsBefore = lane.Adapter.LowApplied;
        Advance(lab, feed, clock, 135, 600);
        Check(lane.Adapter.LowApplied == lowsBefore && browser.Actual == MemoryTarget.Normal, "Live lane: Performance never lowers a session (8 min in the background).");

        // Emergency disable with a session at Low.
        service.SetLiveMode(PolicyMode.Conservative);
        Advance(lab, feed, clock, 605, 700);
        Check(browser.Actual == MemoryTarget.Low, "Live lane: Conservative again, the background session is at Low before the emergency disable.");
        EmergencyReport report = service.EmergencyDisable(directory);
        Check(report is { RestoresRequested: 1, RestoresConfirmed: 1, Unresolved: 0 } && browser.Actual == MemoryTarget.Normal && !lane.Adapter.Armed && lane.Disabled &&
              report.Audit.Single() is { ReadBack: MemoryTarget.Normal, Unresolved: false },
            "Emergency disable: the pending Low path is closed, Normal is requested and confirmed by read-back, and the audit (read only) shows no unresolved session.");
        int writes = browser.Writes;
        Advance(lab, feed, clock, 705, 1300);
        Check(browser.Writes == writes && browser.Actual == MemoryTarget.Normal, "After the emergency disable nothing is written for 10 min.");
        service.Dispose();
        Check(lane.Engine.IsShutDown && !lane.Adapter.Armed, "Shutdown: the actual lane is shut down and its adapter disarmed.");

        // Emergency disable whose restoration fails: reported unresolved, never claimed.
        (lab, feed, sessions, clock, service, lane, directory) = LiveFixture(PolicyMode.Conservative);
        browser = directory.Browsers.Values.Single();
        Advance(lab, feed, clock, 5, 60);
        browser.NormalWriteFault = new InvalidOperationException("restore");
        report = service.EmergencyDisable(directory);
        Check(report is { RestoresRequested: 1, RestoresConfirmed: 0, Unresolved: 1 } && report.Audit.Single() is { ReadBack: MemoryTarget.Low, Unresolved: true } &&
              browser.Actual == MemoryTarget.Low && lane.Engine.View().Sessions.Single().RestoreUnresolved,
            "Emergency disable with a failing restore: reported as 1 unresolved (read-back Low); nothing claims a restore; nothing is reloaded or suspended.");
        service.Dispose();

        // A fault in the live lane never stops the shadow lanes.
        (lab, feed, sessions, clock, service, lane, directory) = LiveFixture(PolicyMode.Conservative);
        directory.Throws = true;
        long shadowEvaluations = service.Lanes[2].Engine.View().Counters.Evaluations;
        long liveEvaluations = lane.Engine.View().Counters.Evaluations;
        Advance(lab, feed, clock, 5, 60);
        Check(service.Faults > 0 && service.Lanes[2].Engine.View().Counters.Evaluations > shadowEvaluations + 10 && service.Lanes[2].Sink.LowRecorded == 1,
            $"A throwing directory in the actual lane is contained ({service.Faults} faults counted); the shadow lanes keep evaluating.");
        Check(service.Lanes[2].Engine.View().Counters.Evaluations - shadowEvaluations == lane.Engine.View().Counters.Evaluations - liveEvaluations,
            "The shadow lanes evaluate in every evaluation, including the ones in which the actual lane faulted (separate containment).");
        service.Dispose();

        // Shutdown without an emergency disable: the adapter is disarmed by the shutdown itself, nothing is restored or written.
        (lab, feed, sessions, clock, service, lane, directory) = LiveFixture(PolicyMode.Conservative);
        browser = directory.Browsers.Values.Single();
        Advance(lab, feed, clock, 5, 60);
        Check(browser.Actual == MemoryTarget.Low && lane.Adapter.Armed, "Live lane before shutdown: the background session is at Low and the adapter is armed.");
        writes = browser.Writes;
        service.Dispose();
        Check(lane.Engine.IsShutDown && !lane.Adapter.Armed && browser.Writes == writes,
            "Shutdown alone disarms the adapter and shuts the lane down; nothing is written (the browsers are about to exit).");

        // Diagnostics: requested, pending, confirmed, failure, unresolved, generation, reason, latency; privacy-safe.
        (lab, feed, sessions, clock, service, lane, directory) = LiveFixture(PolicyMode.Conservative);
        var model = new ShadowPolicyModel(service, new Names());
        model.Attach();
        Advance(lab, feed, clock, 5, 60);
        ShadowActualItem row = model.ActualRows.Single();
        Check(model.ActualTitle.Length > 0 && model.ActualStatus.Contains("Conservative", StringComparison.Ordinal) &&
              row is { RequestedText: "Low", ConfirmedText: "Low", Unresolved: false } && row.GenerationText.Length == 8 && row.LatencyText.Length > 0 &&
              model.ActualTransitions.Count == 1,
            "Diagnostics: the experimental section shows the requested and confirmed target, generation, reason and latency.");
        string all = string.Join("|", model.ActualRows.SelectMany(item => new[] { item.SessionText, item.GenerationText, item.RequestedText, item.PendingText,
            item.ConfirmedText, item.ReasonText, item.FailureText, item.LatencyText }).Concat(model.ActualTransitions).Append(model.ActualStatus));
        Check(!all.Contains("acct", StringComparison.OrdinalIgnoreCase) && !all.Contains("http", StringComparison.OrdinalIgnoreCase) &&
              !all.Contains("127.0.0.1", StringComparison.Ordinal) && !all.Contains('\\') && !all.Contains(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase),
            "Diagnostics: no account or profile identifier, URL, origin or path appears in the experimental section.");
        directory.Browsers.Values.Single().NormalWriteFault = new InvalidOperationException("restore");
        sessions.Facts[0] = sessions.Facts[0] with { Presence = SessionPresence.Visible };
        clock.Now = Sec(61);
        sessions.Raise();
        row = model.ActualRows.Single();
        Check(row.Unresolved && row.ConfirmedText == CapacityText.Get("actual.unresolved") && row.FailureText.Contains("SetterFailed", StringComparison.Ordinal),
            "Diagnostics: a failed restoration is shown as unresolved with its failure type (never as Normal).");
        UiText.Instance.Language = UiLanguage.Portuguese;
        Check(model.ActualTitle == CapacityText.Get("actual.title") && CapacityText.Get("actual.title") != CapacityText.Get("actual.title", UiLanguage.English),
            "Diagnostics: the experimental section follows PT-BR.");
        UiText.Instance.Language = UiLanguage.English;
        model.Detach();
        service.Dispose();
    }

    // ------------------------------------------------------------------ experimental surface

    private static void TestExperimentalSurface()
    {
        Assembly product = typeof(PolicyEngine).Assembly;
        Type[] sinks = product.GetTypes().Where(type => typeof(IPolicyCommandSink).IsAssignableFrom(type) && type is { IsInterface: false, IsAbstract: false }).ToArray();
        Check(sinks.Length == 2 && sinks.Contains(typeof(ShadowPolicySink)) && sinks.Contains(typeof(MemoryTargetAdapter)),
            "Experimental build: exactly two command sinks, the shadow sink and the memory-target adapter.");
        string root = ResourcePolicyTests.SourceRoot();
        string[] product_sources = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "Tests" or "Diagnostics")).ToArray();
        string[] arming = product_sources.Where(path => File.ReadAllText(path).Contains("ArmExperimentalMemoryTargetsForProbe(", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path)).ToArray();
        string[] variable = product_sources.Where(path => File.ReadAllText(path).Contains("DRIFTR_EXPERIMENTAL_MEMORY_TARGETS", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path)).ToArray();
        string[] fromEnvironment = product_sources.Where(path => File.ReadAllText(path).Contains("ExperimentalMemoryTargets.FromEnvironment(", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path)).ToArray();
        Check(arming.SequenceEqual(["MainWindow.ExperimentalMemory.cs"]) && variable.SequenceEqual([Path.Combine("Resources", "Policy", "Experimental", "MemoryTargetAdapter.cs")]) &&
              fromEnvironment.SequenceEqual(["MainWindow.ExperimentalMemory.cs"]),
            "No product path arms the adapter: only the probe entry point exists (no caller in product code), and the authorization is read from one place.");
        string[] settingsLike = product_sources.Where(path => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(path),
                @"MemoryTargetAdapter|ArmExperimentalAdapter|SetLiveMode") &&
            (path.Contains("Settings", StringComparison.OrdinalIgnoreCase) || path.Contains("Library", StringComparison.OrdinalIgnoreCase) ||
             path.Contains("Licens", StringComparison.OrdinalIgnoreCase) || path.EndsWith("App.xaml.cs", StringComparison.Ordinal))).ToArray();
        Check(settingsLike.Length == 0 && typeof(ResourcePolicyService).GetConstructors().SelectMany(ctor => ctor.GetParameters())
                  .All(parameter => parameter.ParameterType != typeof(PokeQuad.Library.LibraryPreferences)),
            "No setting, saved preference, licence or startup argument reaches the adapter; a saved 'Balanced' cannot arm it.");
        foreach (string file in new[] { Path.Combine("Resources", "Policy", "Experimental", "MemoryTargetAdapter.cs"),
                     Path.Combine("Controls", "BrowserPanel.ExperimentalMemory.cs"), "MainWindow.ExperimentalMemory.cs" })
        {
            string[] lines = File.ReadAllLines(Path.Combine(root, file));
            Check(lines[0] == "#if DRIFTR_EXPERIMENTAL_CAPACITY || DRIFTR_OWNER_PREVIEW" && lines[^1] == "#endif",
                $"{file} excludes the regular public build. Runtime reflection separately checks probe and public binaries.");
        }
    }
#endif

#if !DRIFTR_EXPERIMENTAL_CAPACITY
    // ------------------------------------------------------------------ DRIFTR 2.1 public lane (opt-in through the saved mode)

    private static ResourceControlPreferences Mode(PolicyMode mode) => ResourceControlPreferences.Default with { Mode = mode };

    private static (Lab Lab, ResourcePolicyTests.FakeFeed Feed, ResourcePolicyTests.FakeSessions Sessions, ResourcePolicyTests.FakeClock Clock,
        ResourcePolicyService Service, ExperimentalPolicyLane Lane, FakeBrowser Browser) PublicFixture(ResourceControlPreferences? saved = null)
    {
        // The window's order: saved preferences, Start, then the public arming (StartMemoryOptimization).
        var (lab, feed, sessions, clock, service) = ResourcePolicyTests.ServiceFixture();
        if (saved is not null) service.ApplyPreferences(saved);
        service.Start();
        lab.At = ResourceHardeningTests.Epoch;
        ResourceSnapshot first = lab.Sampler.Sample();
        BrowserIdentity identity = PolicyObservations.FromSnapshot(first, ResourcePolicyParameters.Default).Sessions.Values.Single().Browser!.Value;
        var directory = new FakeDirectory();
        var browser = new FakeBrowser
        {
            Id = () => sessions.Facts[0].SessionId, Env = () => sessions.Facts[0].EnvironmentId, PresenceOf = () => sessions.Facts[0].Presence,
            PoppedOf = () => sessions.Facts[0].PoppedOut, StateOf = () => sessions.Facts[0].State, Live = () => identity
        };
        directory.Browsers[sessions.Facts[0].ProfileId] = browser;
        ExperimentalPolicyLane lane = service.ArmMemoryOptimization(engine => new MemoryTargetAdapter(
            new ProfileTreeMemoryAuthorization(ProfilesRoot, () => service.LowAllowedByPreferences), directory, () => engine.ModeEpoch,
            () => clock.Now, engine.IsCurrentLowCommand));
        feed.Publish(first);
        return (lab, feed, sessions, clock, service, lane, browser);
    }

    private static void Advance(Lab lab, ResourcePolicyTests.FakeFeed feed, ResourcePolicyTests.FakeClock clock, int from, int to)
    {
        for (int second = from; second <= to; second += 5)
        {
            clock.Now = Sec(second);
            lab.At = ResourceHardeningTests.Epoch + TimeSpan.FromSeconds(second);
            feed.Tick();
            feed.Publish(lab.Sampler.Sample());
        }
    }

    private static string Status(ResourcePolicyService service) => ResourceControlsModel.StatusKey(service, service.ActualView, out _);

    private static void TestPublicLane()
    {
        // Default: Performance. Armed for every plan, but nothing is ever lowered.
        var (lab, feed, sessions, clock, service, lane, browser) = PublicFixture();
        bool armedTwice;
        try { service.ArmMemoryOptimization(engine => throw new InvalidOperationException("never")); armedTwice = true; }
        catch (InvalidOperationException) { armedTwice = false; }
        Check(!armedTwice && service.MemoryOptimizationAvailable && service.LiveLane == lane && lane.Mode == PolicyMode.Performance &&
              service.Lanes.Count == 3 && service.Lanes.All(shadow => shadow.Engine.Execution == PolicyExecution.Shadow),
            "Public lane: armed once at startup in the saved mode (Performance by default); the three shadow lanes are unchanged.");
        Advance(lab, feed, clock, 5, 600);
        Check(browser is { Writes: 0, Actual: MemoryTarget.Normal } && lane.Adapter.LowApplied == 0 && !service.LowAllowedByPreferences &&
              Status(service) == "controls.reason.performance",
            "Performance (default): 10 min in the background, nothing is written; status explains that Performance never optimizes.");

        // Explicit opt-in (a version 2 Conservative saved after confirmation): Low after the dwell, confirmed by read-back.
        clock.Now = Sec(601);
        service.ApplyPreferences(Mode(PolicyMode.Conservative));
        Advance(lab, feed, clock, 605, 640);
        Check(browser.Actual == MemoryTarget.Low && lane.Adapter.LowApplied == 1 && service.LowAllowedByPreferences &&
              Status(service) == "controls.reason.active" && service.ActualView!.Sessions.Single() is { Confirmed: MemoryTarget.Low, ConfirmedBy: TargetConfirmation.Applied },
            "Opt-in Conservative: the background session is lowered once, confirmed by read-back; status reports it as active.");

        // Visible again: Normal in the same evaluation (safety, not delayed by any cooldown).
        sessions.Facts[0] = sessions.Facts[0] with { Presence = SessionPresence.Visible };
        clock.Now = Sec(641);
        sessions.Raise();
        Check(browser.Actual == MemoryTarget.Normal && lane.Transitions[^1] is { Requested: MemoryTarget.Normal, Safety: true, Reason: PolicyReason.SessionVisible, Outcome: PolicyOutcome.Applied },
            "Visible: Normal is written and confirmed in the same evaluation as the visibility event.");
        Advance(lab, feed, clock, 645, 900);
        Check(browser.Actual == MemoryTarget.Normal && lane.Adapter.LowApplied == 1 && Status(service) == "controls.reason.allVisible",
            "A visible session is never lowered (4 min visible); status says visible sessions are never optimized.");

        // Background again, then popped out: Normal at once.
        sessions.Facts[0] = sessions.Facts[0] with { Presence = SessionPresence.Background };
        clock.Now = Sec(901);
        sessions.Raise();
        Advance(lab, feed, clock, 905, 1000);
        Check(browser.Actual == MemoryTarget.Low && lane.Adapter.LowApplied == 2, "Background again: lowered again after the dwell and cooldown.");
        sessions.Facts[0] = sessions.Facts[0] with { PoppedOut = true };
        clock.Now = Sec(1001);
        sessions.Raise();
        Check(browser.Actual == MemoryTarget.Normal && lane.Transitions[^1] is { Safety: true, Reason: PolicyReason.PoppedOut, Outcome: PolicyOutcome.Applied },
            "Popped out: Normal at once, even though the pop-out is not the main window's visible layout.");
        Advance(lab, feed, clock, 1005, 1300);
        Check(browser.Actual == MemoryTarget.Normal && lane.Adapter.LowApplied == 2, "A popped-out session is never lowered (5 min).");

        // Back to Performance: Normal at once, then nothing for 8 min.
        sessions.Facts[0] = sessions.Facts[0] with { PoppedOut = false };
        clock.Now = Sec(1301);
        sessions.Raise();
        Advance(lab, feed, clock, 1305, 1400);
        Check(browser.Actual == MemoryTarget.Low, "Docked and in the background: lowered again (Conservative).");
        clock.Now = Sec(1401);
        service.ApplyPreferences(Mode(PolicyMode.Performance));
        long lows = lane.Adapter.LowApplied;
        Check(browser.Actual == MemoryTarget.Normal && lane.Transitions[^1] is { Safety: true, Reason: PolicyReason.ModePerformance },
            "Switching back to Performance restores Normal at once.");
        Advance(lab, feed, clock, 1405, 1900);
        Check(lane.Adapter.LowApplied == lows && browser.Actual == MemoryTarget.Normal && !service.LowAllowedByPreferences,
            "After returning to Performance nothing is lowered again (8 min in the background).");

        // Emergency disable with a session at Low: Normal confirmed, adapter disarmed, latched for the run.
        service.ApplyPreferences(Mode(PolicyMode.Conservative));
        Advance(lab, feed, clock, 1905, 2000);
        Check(browser.Actual == MemoryTarget.Low, "Conservative again before the emergency disable: the session is at Low.");
        clock.Now = Sec(2001);
        service.ApplyPreferences(Mode(PolicyMode.Conservative) with { Disabled = true });
        Check(browser.Actual == MemoryTarget.Normal && !lane.Adapter.Armed && service.IsEmergencyLatched && Status(service) == "controls.reason.emergency",
            "Emergency disable: Normal restored and confirmed at once; the adapter refuses every further Low.");
        int writes = browser.Writes;
        service.ApplyPreferences(Mode(PolicyMode.Conservative));
        Advance(lab, feed, clock, 2005, 2600);
        Check(browser.Writes == writes && browser.Actual == MemoryTarget.Normal && service.IsEmergencyLatched,
            "After an emergency disable nothing is lowered for the rest of the run, even if Conservative is saved again (10 min).");
        service.Dispose();
        Check(lane.Engine.IsShutDown && browser.Writes == writes, "Shutdown writes nothing (the browsers are about to exit).");

        // A 2.0 file that selected Conservative is not an opt-in: it upgrades to Performance and never lowers.
        ResourceControlPreferences upgraded = ResourceControlPreferences.FromVersion1(new ResourceControlPreferences(1, PolicyMode.Conservative, MemoryBudgetKind.Automatic, null, false))!;
        (lab, feed, sessions, clock, service, lane, browser) = PublicFixture(upgraded);
        Advance(lab, feed, clock, 5, 600);
        Check(upgraded.Mode == PolicyMode.Performance && lane.Mode == PolicyMode.Performance && browser.Writes == 0,
            "Upgrade from 2.0 with Conservative saved: the lane starts in Performance and nothing is written (10 min).");
        service.Dispose();

        // Balanced: no pressure, no budget → nothing; unknown pressure → nothing (fails safe).
        (lab, feed, sessions, clock, service, lane, browser) = PublicFixture(Mode(PolicyMode.Balanced));
        Advance(lab, feed, clock, 5, 600);
        Check(browser.Writes == 0 && Status(service) == "controls.reason.noPressure",
            "Balanced without memory pressure or budget excess: nothing is lowered (10 min); status says Balanced waits for pressure.");
        lab.System = lab.System! with { PhysicalAvailable = false };
        Advance(lab, feed, clock, 605, 1300);
        Check(browser.Writes == 0 && Status(service) == "controls.reason.pressureUnknown",
            "Balanced with Windows memory pressure unavailable: nothing is lowered; status says the measurement is unavailable.");

        // Balanced under sustained pressure lowers; when the measurement then disappears, Normal returns after the grace.
        lab.System = lab.System with { PhysicalAvailable = true, AvailablePhysicalBytes = 1L << 29, MemoryLoadPercent = 97 };
        Advance(lab, feed, clock, 1305, 1600);
        Check(browser.Actual == MemoryTarget.Low && lane.Adapter.LowApplied == 1,
            "Balanced under sustained high Windows memory pressure: the background session is lowered (confirmed).");
        lab.System = lab.System with { PhysicalAvailable = false };
        Advance(lab, feed, clock, 1605, 2400);
        Check(browser.Actual == MemoryTarget.Normal && lane.Adapter.NormalApplied >= 1,
            "Pressure unmeasurable for longer than the grace period: the session is returned to Normal (fail safe).");

        // The Resource Manager shows the same status text, in both languages.
        var model = new ResourceControlsModel(service, service.Preferences, null);
        model.Render(null, ResourceHardeningTests.Epoch + TimeSpan.FromSeconds(2400));
        string english = model.Summary!.Availability;
        UiText.Instance.Language = UiLanguage.Portuguese;
        model.Render(null, ResourceHardeningTests.Epoch + TimeSpan.FromSeconds(2400));
        string portuguese = model.Summary!.Availability;
        UiText.Instance.Language = UiLanguage.English;
        Check(english == ResourceControlsModel.StatusText(service, service.ActualView, UiText.Instance) && portuguese != english && portuguese.Length > 0 &&
              !english.Contains('%') && !portuguese.Contains('%'),
            "Resource Manager status: the explanation is shown in English and Portuguese and never states a savings percentage.");
        service.Dispose();

        // Monitoring unavailable: no lane, status says so.
        Check(ResourceControlsModel.StatusKey(null, null, out _) == "controls.reason.unavailable",
            "Without the policy service, optimization is reported unavailable (nothing can be lowered).");
    }

    // ------------------------------------------------------------------ DRIFTR 2.1 public surface

    private static void TestPublicSurface()
    {
        Assembly product = typeof(PolicyEngine).Assembly;
        string[] privateTypes = ["ExperimentalMemoryTargets", "MemoryTargetAuthorization", "ExperimentalMemoryTargetContext",
            "OwnerPreviewMemoryAuthorization", "OwnerPreviewLease"];
        Check(!product.GetTypes().Any(type => privateTypes.Contains(type.Name)),
            "Public build: no synthetic or owner-preview authorization type exists in DRIFTR.dll.");
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        string[] fixtureMembers = ["ArmExperimentalAdapter", "SetLiveMode", "EmergencyDisable", "ClearLiveLockout", "SimulateMode", "SimulateDisabled",
            "InjectedPressure", "InjectedApplicationRam", "ArmOwnerPreviewAdapter", "SetOwnerPreviewConsent"];
        Check(typeof(ResourcePolicyService).GetMembers(all).All(member => !fixtureMembers.Contains(member.Name)) &&
              typeof(PokeQuad.MainWindow).GetMembers(all).All(member => member.Name is not ("ArmExperimentalMemoryTargetsForProbe" or "StartOwnerPreviewMemory")),
            "Public build: no probe fixture, synthetic arming, owner-preview arming or consent member exists.");
        byte[] image = File.ReadAllBytes(product.Location);
        bool contains(string text, Encoding encoding) => image.AsSpan().IndexOf(encoding.GetBytes(text)) >= 0;
        string[] strings = ["DRIFTR_EXPERIMENTAL_MEMORY_TARGETS", "synthetic-adapter-v1", "license/owner-preview-memory", "actual.title"];
        Check(strings.All(text => !contains(text, Encoding.Unicode) && !contains(text, Encoding.UTF8)),
            "Public build: DRIFTR.dll contains neither the synthetic authorization variable or value, the owner-preview endpoint, nor the diagnostics lane text.");

        string root = ResourcePolicyTests.SourceRoot();
        string[] productSources = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "Tests" or "Diagnostics")).ToArray();
        string[] arming = productSources.Where(path => File.ReadAllText(path).Contains("ArmMemoryOptimization(", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path)).Order().ToArray();
        Check(arming.SequenceEqual(["MainWindow.MemoryOptimization.cs", Path.Combine("Resources", "Policy", "ResourcePolicyService.Live.cs")]),
            "Only the main window arms the public lane (declared in the policy service).");
        string[] licensing = productSources.Where(path => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(path),
                @"MemoryTargetAdapter|ArmMemoryOptimization|LowAllowedByPreferences") &&
            (path.Contains("Licens", StringComparison.OrdinalIgnoreCase) || path.Contains("Billing", StringComparison.OrdinalIgnoreCase) ||
             path.Contains("Entitlement", StringComparison.OrdinalIgnoreCase))).ToArray();
        string memory = File.ReadAllText(Path.Combine(root, "MainWindow.MemoryOptimization.cs"));
        Check(licensing.Length == 0 && !System.Text.RegularExpressions.Regex.IsMatch(memory, @"_licenseCoordinator|Plan|Entitlement|MaxSessions|HttpClient"),
            "The public lane depends on no plan, licence, entitlement or server: FREE, PRO and ULTRA behave the same.");
        string window = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        int owner = window.IndexOf("StartOwnerPreviewMemory(_resourcePolicy);", StringComparison.Ordinal);
        int pub = window.IndexOf("StartMemoryOptimization(_resourcePolicy);", StringComparison.Ordinal);
        Check(owner > 0 && pub > owner && window.LastIndexOf("#elif !DRIFTR_EXPERIMENTAL_CAPACITY", pub, StringComparison.Ordinal) > owner,
            "Startup arms the owner preview's own lane in private builds and the public lane otherwise (never both; never in the probe build).");
        string settings = File.ReadAllText(Path.Combine(root, "SettingsWindow.xaml.cs")) + File.ReadAllText(Path.Combine(root, "ResourceManagerWindow.Controls.cs"));
        Check(System.Text.RegularExpressions.Regex.Matches(settings, @"MemoryOptimizationConsent\.Confirm\(").Count == 2,
            "Settings and the Resource Manager both ask for confirmation before saving Balanced or Conservative.");

        Func<Window?, string, string, bool> original = MemoryOptimizationConsent.Prompt;
        var asked = new List<string>();
        bool answer = false;
        MemoryOptimizationConsent.Prompt = (_, title, body) => { asked.Add(title + "|" + body); return answer; };
        try
        {
            Check(MemoryOptimizationConsent.Confirm(null, PolicyMode.Conservative, PolicyMode.Performance) &&
                  MemoryOptimizationConsent.Confirm(null, PolicyMode.Balanced, PolicyMode.Balanced) && asked.Count == 0,
                "Consent: Performance and the already-saved mode are never asked about.");
            Check(!MemoryOptimizationConsent.Confirm(null, PolicyMode.Performance, PolicyMode.Conservative) && asked.Count == 1 &&
                  asked[0].Contains("Conservative", StringComparison.Ordinal) && asked[0].Contains("working set", StringComparison.Ordinal) &&
                  asked[0].Contains("never suspended", StringComparison.Ordinal) && !asked[0].Contains('%'),
                "Consent: Conservative asks first (declined here: not saved); the question names the mode, working set vs committed memory and the safety rules, and no percentage.");
            answer = true;
            UiText.Instance.Language = UiLanguage.Portuguese;
            Check(MemoryOptimizationConsent.Confirm(null, PolicyMode.Performance, PolicyMode.Balanced) && asked[^1].Contains("Equilibrado", StringComparison.Ordinal),
                "Consent: Balanced asks in Portuguese too, and a confirmed answer allows saving.");
        }
        finally
        {
            UiText.Instance.Language = UiLanguage.English;
            MemoryOptimizationConsent.Prompt = original;
        }
        foreach (UiLanguage language in new[] { UiLanguage.English, UiLanguage.Portuguese })
        {
            UiText.Instance.Language = language;
            string[] keys = ["controls.memory.note", "controls.confirm.safety", "controls.Balanced.help", "controls.Conservative.help", "settings.memory.body"];
            Check(keys.All(key => UiText.Instance[key].Length > 20 && !UiText.Instance[key].Contains('%')),
                $"{language}: the memory optimization texts exist and promise no savings percentage.");
        }
        UiText.Instance.Language = UiLanguage.English;
    }
#endif
}
