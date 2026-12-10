using System.Collections.Immutable;
using System.Reflection;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using PokeQuad.Library;
using PokeQuad.Presentation;
using PokeQuad.Resources;
using PokeQuad.Sessions;
using static DynamicSessionTests;

/// <summary>
/// DRIFTR 2.0 Phase 5D.1 resource monitoring hardening. Regression tests for the Phase 5C independent audit findings
/// (M1 attribution quality isolation, L1 process census, L2 per-metric CPU quality, L3 test gaps, L4 subscriber
/// isolation, I1 nullable pressure, I2 incident identity, I4 PID-reuse race) and the audit's adversarial checks and
/// seeded randomized topology validation. Synthetic data only: no window, WebView2, real profile or network.
/// </summary>
internal static class ResourceHardeningTests
{
    internal static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    internal static readonly int[] FuzzSeeds = [5150, 20261205];
    internal const int FuzzIterations = 4000;

    internal static void Run()
    {
        UiText.Instance.Language = UiLanguage.English;
        TestFaultedAccountAmongHealthy();
        TestFailedDiscoveryStaysLocal();
        TestStartingAndStoppingEnvironments();
        TestPartialCountersStayLocal();
        TestRetryReplacesGeneration();
        TestSharedProcessOwnership();
        TestGlobalVersusLocalCoverage();
        TestOwnershipGuards();
        TestCpuCoverage();
        TestSidebarMetricQuality();
        TestProcessCensus();
        TestPressureIsNullable();
        TestIncidentIdentity();
        TestPidReuseRace();
        foreach (int seed in FuzzSeeds) TestRandomTopologies(seed, FuzzIterations);
        SingleThreadContext.Run(TestSubscriberIsolationAsync);
        SingleThreadContext.Run(TestTimerAndMeasurementIsolationAsync);
        Console.WriteLine("Phase 5D.1 resource hardening tests passed.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS: {message}");
    }

    private static ResourceAccountRow Account(AttributedResourceSnapshot snapshot, string profile) =>
        snapshot.Accounts.Single(row => row.Session.ProfileId == profile);

    private static ResourceGameRow Game(AttributedResourceSnapshot snapshot, string game) =>
        snapshot.Games.Single(row => row.GameId == game);

    // An empty bucket of an incomplete scope has no value (nothing was measured), which adds nothing.
    private static bool Reconciles(AttributedResourceSnapshot s) =>
        s.Application.PrivateWorkingSet.Value == (s.Host.PrivateWorkingSet.Value ?? 0) + s.Games.Sum(g => g.Usage.PrivateWorkingSet.Value ?? 0)
            + (s.Shared.PrivateWorkingSet.Value ?? 0) + (s.Unattributed.PrivateWorkingSet.Value ?? 0)
        && s.Application.PrivateCommit.Value == (s.Host.PrivateCommit.Value ?? 0) + s.Games.Sum(g => g.Usage.PrivateCommit.Value ?? 0)
            + (s.Shared.PrivateCommit.Value ?? 0) + (s.Unattributed.PrivateCommit.Value ?? 0);

    // Two games, four accounts; the fourth account's environment is set up by each test.
    private static Lab HealthyFleet(out Guid faultedEnvironment, bool discovered, SessionState faultedState = SessionState.Faulted)
    {
        var lab = new Lab();
        lab.P(1, null, MonitoredProcessKind.Host, 100);
        Guid a = lab.Account("a", "g1");
        lab.P(2, a, MonitoredProcessKind.Browser, 10);
        lab.P(3, a, MonitoredProcessKind.Renderer, 20);
        Guid b = lab.Account("b", "g1", presence: SessionPresence.Background);
        lab.P(4, b, MonitoredProcessKind.Browser, 30);
        lab.P(5, b, MonitoredProcessKind.Renderer, 40);
        Guid c = lab.Account("c", "g2");
        lab.P(6, c, MonitoredProcessKind.Browser, 50);
        lab.P(7, c, MonitoredProcessKind.Renderer, 60);
        faultedEnvironment = lab.Env(discovered: discovered);
        lab.Owner("d", "g2", faultedEnvironment, faultedState, SessionPresence.Background);
        return lab;
    }

    // ------------------------------------------------------------------ M1

    private static void TestFaultedAccountAmongHealthy()
    {
        // Audit 5C reproduction: after BrowserProcessExited the faulted session keeps its lease and WebView2 reports
        // no processes. A successful empty read is a discovery, not a failure.
        Lab lab = HealthyFleet(out _, discovered: true);
        ResourceSnapshot raw = lab.Sampler.Sample();
        AttributedResourceSnapshot s = raw.Attribution!;
        Assert(new[] { "a", "b", "c" }.All(p => Account(s, p).AttributionQuality == ResourceQuality.Complete)
               && Game(s, "g1").AttributionQuality == ResourceQuality.Complete && Game(s, "g2").AttributionQuality == ResourceQuality.Complete,
            "M1: one faulted account with an empty environment leaves every healthy account and both games Complete.");
        Assert(Account(s, "d") is { Session.State: SessionState.Faulted, AttributionQuality: ResourceQuality.Complete,
                   Usage: { Processes: 0, PrivateWorkingSet.Value: 0 } },
            "M1: a faulted session with a successfully read empty environment is measured as zero, its lifecycle stays Faulted.");
        Assert(s is { TopologyComplete: true, Coverage: { IsComplete: true, EnvironmentsEmpty: 1, EnvironmentsFailed: 0 } }
               && s.Application.PrivateWorkingSet.Quality == ResourceQuality.Complete && raw.Status == SampleStatus.Complete
               && s.Sessions == new RunningResourceSessions(3, 2, 1) && Reconciles(s),
            "M1: application coverage stays complete and reconciles; running counts exclude the faulted session.");
        var summary = new ResourceSummary();
        summary.Apply(raw, 4);
        Assert(summary.State == ResourceDisplayState.Live && summary.DetailText == "7 measured DRIFTR processes, each counted once",
            "M1: the sidebar stays Live while an unrelated account is faulted, and labels totals as measured processes.");
    }

    private static void TestFailedDiscoveryStaysLocal()
    {
        Lab lab = HealthyFleet(out Guid failed, discovered: false);
        ResourceSnapshot raw = lab.Sampler.Sample();
        AttributedResourceSnapshot s = raw.Attribution!;
        Assert(new[] { "a", "b", "c" }.All(p => Account(s, p).AttributionQuality == ResourceQuality.Complete)
               && Game(s, "g1").AttributionQuality == ResourceQuality.Complete,
            "M1: a failed discovery of one environment never lowers unrelated accounts or games.");
        Assert(Account(s, "d") is { AttributionQuality: ResourceQuality.Unavailable, Usage.PrivateWorkingSet.Value: null }
               && Game(s, "g2") is { AttributionQuality: ResourceQuality.Partial, Usage.PrivateWorkingSet.Value: 110 },
            "M1: the failed account is Unavailable (never zero) and only its own game is Partial.");
        Assert(s is { TopologyComplete: false, Coverage: { DiscoverySucceeded: true, EnvironmentsFailed: 1, IsComplete: false } }
               && s.Environments.Single(row => row.Environment.EnvironmentId == failed).Environment.FailureType == "COMException"
               && s.Application.PrivateWorkingSet is { Quality: ResourceQuality.Partial, Measured: 7, Observed: 7 }
               && raw.Status == SampleStatus.Partial && Reconciles(s),
            "M1: application-level uncertainty is preserved: a failed environment read keeps the application total Partial.");
    }

    private static void TestStartingAndStoppingEnvironments()
    {
        var lab = new Lab();
        lab.P(1, null, MonitoredProcessKind.Host, 1);
        Guid stopping = lab.Env();
        lab.Owner("stopping-empty", "g", stopping, SessionState.Stopping);
        Guid draining = lab.Env();
        lab.Owner("stopping-draining", "g", draining, SessionState.Stopping);
        lab.P(2, draining, MonitoredProcessKind.Browser, 70);
        Guid starting = lab.Env();
        lab.Owner("starting", "g", starting, SessionState.Starting);
        lab.Owner("starting-no-lease", "g", null, SessionState.Starting);
        Guid running = lab.Env();
        lab.Owner("running-empty", "h", running);
        Guid healthy = lab.Account("healthy", "h");
        lab.P(3, healthy, MonitoredProcessKind.Browser, 5);
        AttributedResourceSnapshot s = lab.Sample();
        Assert(Account(s, "stopping-empty") is { AttributionQuality: ResourceQuality.Complete, Usage.PrivateWorkingSet.Value: 0 }
               && Account(s, "stopping-draining") is { AttributionQuality: ResourceQuality.Complete, Usage.PrivateWorkingSet.Value: 70 }
               && Account(s, "starting") is { AttributionQuality: ResourceQuality.Complete, Usage.Processes: 0 },
            "M1: stopping and starting sessions are not required to have processes; remaining processes stay attributed.");
        Assert(Account(s, "starting-no-lease").AttributionQuality == ResourceQuality.Unavailable
               && Account(s, "running-empty") is { AttributionQuality: ResourceQuality.Unavailable, Usage.PrivateWorkingSet.Value: null }
               && Account(s, "healthy").AttributionQuality == ResourceQuality.Complete && s.TopologyComplete,
            "M1: a running session with no processes cannot prove zero usage; only that account is Unavailable.");
    }

    private static void TestPartialCountersStayLocal()
    {
        Lab lab = HealthyFleet(out _, discovered: true);
        lab.Counters[3] = lab.Counters[3] with { PrivateWorkingSetBytes = null };
        AttributedResourceSnapshot s = lab.Sample();
        Assert(Account(s, "a") is { AttributionQuality: ResourceQuality.Complete, Usage.PrivateWorkingSet: { Value: 10, Measured: 1, Observed: 2, Quality: ResourceQuality.Partial } }
               && Account(s, "a").Usage.PrivateCommit.Quality == ResourceQuality.Complete
               && Account(s, "b").Usage.PrivateWorkingSet.Quality == ResourceQuality.Complete
               && Game(s, "g1").Usage.PrivateWorkingSet.Quality == ResourceQuality.Partial
               && Game(s, "g2").Usage.PrivateWorkingSet.Quality == ResourceQuality.Complete
               && s.Application.PrivateWorkingSet.Quality == ResourceQuality.Partial && s.Application.PrivateCommit.Quality == ResourceQuality.Complete,
            "M1/L2: a missing counter lowers only that metric of its account, its game and the application.");
    }

    private static void TestRetryReplacesGeneration()
    {
        var lab = new Lab();
        lab.P(1, null, MonitoredProcessKind.Host, 1);
        Guid first = lab.Account("p", "g");
        lab.P(2, first, MonitoredProcessKind.Browser, 9);
        Guid other = lab.Account("q", "g");
        lab.P(3, other, MonitoredProcessKind.Browser, 9);
        ResourceSessionOwner original = Account(lab.Sample(), "p").Session;
        lab.Journal.Record(lab.At, "p", original.SessionId, first, CoreWebView2ProcessFailedKind.BrowserProcessExited);
        lab.SetState("p", SessionState.Faulted);
        lab.Processes.RemoveAll(process => process.EnvironmentId == first);
        AttributedResourceSnapshot faulted = lab.Sample();
        Assert(faulted.CurrentFailures.Length == 1 && faulted.IsCurrent(faulted.RecentFailures[0])
               && Account(faulted, "q").AttributionQuality == ResourceQuality.Complete,
            "Retry: while faulted, the incident is current and the other account is unaffected.");
        lab.Sessions.RemoveAll(owner => owner.ProfileId == "p");
        lab.Environments.RemoveAll(env => env.EnvironmentId == first);
        Guid replacement = lab.Account("p", "g");
        lab.P(4, replacement, MonitoredProcessKind.Browser, 11);
        AttributedResourceSnapshot repaired = lab.Sample();
        Assert(Account(repaired, "p") is { AttributionQuality: ResourceQuality.Complete, Usage.PrivateWorkingSet.Value: 11 } row
               && row.Session.SessionId != original.SessionId && row.Session.EnvironmentId == replacement && replacement != first
               && repaired.Processes.All(process => process.EnvironmentId != first)
               && repaired.RecentFailures.Length == 1 && repaired.CurrentFailures.IsEmpty,
            "Retry: a new session and environment generation replaces the old one; the old incident becomes history, never deleted.");
    }

    private static void TestSharedProcessOwnership()
    {
        Lab lab = HealthyFleet(out _, discovered: true);
        Guid a = lab.Sessions.Single(owner => owner.ProfileId == "a").EnvironmentId!.Value;
        Guid c = lab.Sessions.Single(owner => owner.ProfileId == "c").EnvironmentId!.Value;
        lab.Processes.Add(new(9, MonitoredProcessKind.Utility, null, a));
        lab.P(9, c, MonitoredProcessKind.Utility, 1000);
        AttributedResourceSnapshot s = lab.Sample();
        Assert(s.Processes.Single(row => row.ProcessId == 9) is { Ownership: ResourceOwnership.Shared, EnvironmentId: null }
               && s.Shared.PrivateWorkingSet.Value == 1000
               && Account(s, "a").AttributionQuality == ResourceQuality.Partial && Account(s, "c").AttributionQuality == ResourceQuality.Partial
               && Account(s, "b").AttributionQuality == ResourceQuality.Complete && Account(s, "d").AttributionQuality == ResourceQuality.Complete
               && Game(s, "g1").Usage.PrivateWorkingSet.Value == 100 && Reconciles(s) && s.TopologyComplete,
            "M1: a process claimed by two environments is one Shared row; only the two claiming accounts are Partial.");
    }

    private static void TestGlobalVersusLocalCoverage()
    {
        Lab lab = HealthyFleet(out _, discovered: true);
        lab.P(40, Guid.NewGuid(), MonitoredProcessKind.Renderer, 400); // environment not in the topology
        AttributedResourceSnapshot unknown = lab.Sample();
        Assert(unknown.Unattributed.PrivateWorkingSet.Value == 400 && unknown.TopologyComplete
               && unknown.Accounts.Where(row => row.Session.ProfileId != "d").All(row => row.AttributionQuality == ResourceQuality.Complete),
            "Coverage: processes of an unknown environment are Unattributed and do not lower any account.");

        lab.Owner("lost", "g3", null, SessionState.Running);
        AttributedResourceSnapshot lost = lab.Sample();
        Assert(lost is { TopologyComplete: false, Coverage.RunningSessionsWithoutEnvironment: 1 }
               && Account(lost, "lost").AttributionQuality == ResourceQuality.Unavailable
               && Account(lost, "a").AttributionQuality == ResourceQuality.Complete
               && lost.Application.PrivateWorkingSet.Quality == ResourceQuality.Partial,
            "Coverage: a running session without a lease is global uncertainty (application Partial) but local to its account.");

        lab.DiscoveryThrows = true;
        ResourceSnapshot failed = lab.Sampler.Sample();
        Assert(failed is { Status: SampleStatus.Failed, Attribution: { Coverage.DiscoverySucceeded: false, TopologyComplete: false } }
               && failed.Attribution!.Accounts.IsEmpty && failed.Attribution.Application.PrivateWorkingSet.Value is null,
            "Coverage: a failed discovery call is global: nothing is reported as measured.");
    }

    private static void TestOwnershipGuards()
    {
        var lab = new Lab();
        lab.P(1, null, MonitoredProcessKind.Host, 10);
        Guid good = lab.Account("good", "g");
        lab.P(2, good, MonitoredProcessKind.Browser, 100);
        Guid zero = lab.Env(leases: 0);
        lab.Owner("zero", "g", zero);
        lab.P(3, zero, MonitoredProcessKind.Browser, 1000);
        Guid multi = lab.Env(leases: 2);
        lab.Owner("multi", "g", multi);
        lab.P(4, multi, MonitoredProcessKind.Browser, 2000);
        Guid storage = lab.Env();
        lab.Owner("storage", "g", storage, shared: true);
        lab.P(5, storage, MonitoredProcessKind.Browser, 4000);
        Guid two = lab.Env();
        lab.Owner("two-a", "h", two);
        lab.Owner("two-b", "h", two);
        lab.P(6, two, MonitoredProcessKind.Browser, 8000);
        AttributedResourceSnapshot s = lab.Sample();
        Assert(Account(s, "zero") is { AttributionQuality: ResourceQuality.Unavailable, Usage.PrivateWorkingSet.Value: null }
               && s.Processes.Single(row => row.ProcessId == 3).Ownership == ResourceOwnership.Unattributed,
            "L3 (audit ownership-accepts-zero-lease): a zero-lease environment's processes stay unattributed.");
        Assert(s.Processes.Single(row => row.ProcessId == 4).Ownership == ResourceOwnership.Shared
               && Account(s, "multi").Usage.PrivateWorkingSet.Value is null,
            "L3 (audit ownership-ignores-multi-lease): an environment with two leases is shared even with one known owner.");
        Assert(s.Processes.Single(row => row.ProcessId == 5).Ownership == ResourceOwnership.Shared
               && Account(s, "storage").Usage.PrivateWorkingSet.Value is null,
            "L3 (audit ownership-ignores-shared-storage): shared-storage sessions are never given exclusive bytes.");
        Assert(s.Processes.Single(row => row.ProcessId == 6).Ownership == ResourceOwnership.Shared
               && Game(s, "h").Usage.PrivateWorkingSet.Value is null && Game(s, "g").Usage.PrivateWorkingSet.Value == 100
               && Account(s, "good").AttributionQuality == ResourceQuality.Complete && Reconciles(s),
            "L3: two owners of one environment share; guarded bytes never reach a game total and the rest reconciles.");
    }

    // ------------------------------------------------------------------ L2 and CPU edge cases

    private static void TestCpuCoverage()
    {
        var lab = new Lab();
        lab.P(1, null, MonitoredProcessKind.Host, 10);
        Guid env = lab.Account("p", "g");
        lab.P(2, env, MonitoredProcessKind.Browser, 10);
        ResourceSnapshot first = lab.Sampler.Sample();
        Assert(first.Attribution!.CpuInterval is null && first.Attribution.Application.CpuPercentOfMachine is { Value: null, Quality: ResourceQuality.Unavailable }
               && first.CpuPercentOfMachine is null,
            "L2: the first sample has no CPU value and says so.");

        long previous = lab.FileTime;
        lab.At += TimeSpan.FromSeconds(5);
        lab.SetCpu(1, 1);
        lab.SetCpu(2, 2);
        lab.P(3, env, MonitoredProcessKind.Renderer, 10, created: previous + TimeSpan.TicksPerSecond); // new since the last sample
        lab.SetCpu(3, 1);
        lab.P(4, env, MonitoredProcessKind.Gpu, 10, created: previous - 10 * TimeSpan.TicksPerSecond); // old but never seen
        lab.SetCpu(4, 1000);
        AttributedResourceSnapshot s = lab.Sample();
        Assert(s.Processes.Single(row => row.ProcessId == 3).CpuPercentOfMachine == 5,
            "L2: a process created after the previous sample counts its whole CPU time.");
        Assert(s.Processes.Single(row => row.ProcessId == 4).CpuPercentOfMachine is null
               && s.Application.CpuPercentOfMachine is { Measured: 3, Observed: 4, Quality: ResourceQuality.Partial, Value: 20 },
            "L3 (audit cpu-lifetime-for-old-process): an old process without a previous counter has no CPU, never its lifetime.");

        lab.At += TimeSpan.FromSeconds(5);
        lab.Counters[2] = lab.Counters[2] with { CreationTime = lab.FileTime - TimeSpan.TicksPerSecond, CpuTime = TimeSpan.FromSeconds(1) };
        AttributedResourceSnapshot reused = lab.Sample();
        Assert(reused.Processes.Single(row => row.ProcessId == 2).CpuPercentOfMachine == 5,
            "L2: a replaced process (same PID, new creation time) counts only its own CPU, never a negative delta.");
    }

    private static void TestSidebarMetricQuality()
    {
        var lab = new Lab();
        lab.P(1, null, MonitoredProcessKind.Host, 10);
        Guid env = lab.Account("p", "g");
        lab.P(2, env, MonitoredProcessKind.Browser, 10);
        var summary = new ResourceSummary();
        summary.Apply(lab.Sampler.Sample(), 4);
        Assert(summary is { State: ResourceDisplayState.Live, CpuCaption: "Needs a second sample", CpuQuality: null, CpuCoverageText: "" },
            "L2: before the second sample CPU is waiting, not partial.");

        long previous = lab.FileTime;
        lab.At += TimeSpan.FromSeconds(5);
        lab.SetCpu(2, 2);
        lab.P(3, env, MonitoredProcessKind.Renderer, 10, created: previous - TimeSpan.TicksPerSecond);
        ResourceSnapshot partial = lab.Sampler.Sample();
        summary.Apply(partial, 4);
        Assert(partial.Status == SampleStatus.Complete && summary.State == ResourceDisplayState.Partial
               && summary.CpuValue == "10.0 %" && summary.CpuCaption == "Partial · 2 of 3 processes measured"
               && summary.CpuQuality == ResourceQuality.Partial && summary.CpuCoverageText == "Measured 2 of 3 processes"
               && summary.DetailText == "CPU was measured for 2 of 3 processes; the rest need a second sample.",
            "L2 (audit): a partial CPU sum keeps its value but is never presented as Live or fully measured.");

        lab.At += TimeSpan.FromSeconds(5);
        foreach (int pid in new[] { 1, 2, 3 }) lab.Counters[pid] = lab.Counters[pid] with { CpuTime = TimeSpan.FromSeconds(-1) };
        summary.Apply(lab.Sampler.Sample(), 4);
        Assert(summary.CpuValue == "—" && summary.CpuCaption == "Unavailable" && !summary.HasCpuBar
               && summary.CpuQuality == ResourceQuality.Unavailable && summary.State == ResourceDisplayState.Partial,
            "L2: unavailable CPU after the first sample is shown as unavailable, never as 0 %.");

        foreach (int pid in new[] { 1, 2, 3 }) lab.Counters[pid] = lab.Counters[pid] with { PrivateWorkingSetBytes = null, CpuTime = TimeSpan.Zero };
        summary.Apply(lab.Sampler.Sample(), 4);
        Assert(summary.RamDisplay == "Unavailable" && !summary.HasRamBar && summary.RamQuality == ResourceQuality.Unavailable
               && summary.CommitDisplay != "Unavailable" && summary.CommitQuality == ResourceQuality.Complete,
            "L3 (audit sidebar-missing-ram-zero): missing private working set is shown as Unavailable, never 0 MiB.");

        lab.Counters[1] = lab.Counters[1] with { PrivateWorkingSetBytes = 64L << 20 };
        summary.Apply(lab.Sampler.Sample(), 4);
        Assert(summary.RamDisplay == "64 MiB" && summary.RamQuality == ResourceQuality.Partial && summary.RamCoverageText == "Measured 1 of 3 processes",
            "L2: a partial RAM figure carries its coverage.");

        ResourceSnapshot fresh = lab.Sampler.Sample();
        summary.Apply(fresh with { At = DateTimeOffset.UtcNow.AddMinutes(5) }, 4);
        Assert(summary.CheckFreshness(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(16)) && summary.State == ResourceDisplayState.Stale,
            "L3 (audit sidebar-stale-ignores-future): a measurement time in the future is treated as stale, not current.");
        summary.Apply(fresh with { At = DateTimeOffset.UtcNow }, 4);
        Assert(!summary.CheckFreshness(DateTimeOffset.UtcNow.AddSeconds(5), TimeSpan.FromSeconds(16)) && !summary.IsStale
               && summary.CheckFreshness(DateTimeOffset.UtcNow.AddSeconds(40), TimeSpan.FromSeconds(16)) && summary.IsStale,
            "Freshness: a recent sample is current and an old one is labelled out of date.");
    }

    // ------------------------------------------------------------------ L1 process census

    private static void TestProcessCensus()
    {
        var lab = new Lab(census: true);
        long t = lab.FileTime;
        long S(int seconds) => t + seconds * TimeSpan.TicksPerSecond;
        lab.P(1, null, MonitoredProcessKind.Host, 100, created: S(-100));
        Guid a = lab.Account("a", "g");
        lab.P(2, a, MonitoredProcessKind.Browser, 10, created: S(-90));
        lab.P(3, a, MonitoredProcessKind.Renderer, 10, created: S(-80));
        Guid b = lab.Account("b", "g");
        lab.P(4, b, MonitoredProcessKind.Browser, 10, created: S(-90));
        lab.P(5, b, MonitoredProcessKind.Renderer, 10, created: S(-80));
        lab.Tree = [new(2, 1), new(3, 2), new(4, 1), new(5, 4),
            new(20, 2), new(21, 4), new(33, 20), new(34, 1),
            new(30, 999), new(31, 2), new(32, 2), new(35, 2), new(36, 36)];
        lab.Counter(20, 7, S(-89));
        lab.Counter(21, 9, S(-89));
        lab.Counter(33, 3, S(-50));
        lab.Counter(34, 5, S(-60));
        lab.Counter(30, 1000, S(-60));
        lab.Counter(31, 1000, S(-200)); // older than its supposed parent: the parent PID was reused
        lab.Counter(32, 1000, S(1));    // created after discovery started
        lab.Counter(36, 1000, S(-60));  // its own parent: never reachable
        AttributedResourceSnapshot s = lab.Sample();
        ResourceProcessCensus census = s.Census;
        Assert(census is { Status: ProcessCensusStatus.Completed, SdkProcesses: 4, SdkProcessesInTree: 4, ExcludedAfterDiscovery: 1, Unverified: 2 }
               && census.AdditionalRows.Select(row => row.ProcessId).Order().SequenceEqual([20, 21, 33, 34])
               && census.Additional.PrivateWorkingSet is { Value: 24, Quality: ResourceQuality.Complete },
            "L1: the census finds verified WebView2 descendants missing from WebView2's lists and measures them.");
        Assert(!lab.ReadPids.Contains(30) && !lab.ReadPids.Contains(36) && census.AdditionalRows.All(row => row.ProcessId is not (30 or 31 or 32 or 35 or 36)),
            "L1: unrelated, PID-reused, late and inaccessible processes are never read or attributed.");
        Assert(census.AdditionalRows.Single(row => row.ProcessId == 20) is { EnvironmentId: var envA, Ownership: ResourceOwnership.Account, Kind: MonitoredProcessKind.Other } && envA == a
               && census.AdditionalRows.Single(row => row.ProcessId == 33).EnvironmentId == a
               && census.AdditionalRows.Single(row => row.ProcessId == 34) is { EnvironmentId: null, Ownership: ResourceOwnership.Unattributed },
            "L1: a helper inherits its verified parent's environment; a direct host child has no environment.");
        Assert(s.Application.Processes == 5 && s.Application.PrivateWorkingSet.Value == 140 && Account(s, "a").Usage.PrivateWorkingSet.Value == 20
               && Reconciles(s),
            "L1: measured totals keep the WebView2-reported contract; census processes are reported separately.");
        var summary = new ResourceSummary();
        summary.Apply(lab.Sampler.Sample(), 4);
        Assert(summary.CoverageText.StartsWith("4 more WebView2 helper processes", StringComparison.Ordinal),
            "L1: the sidebar model states how many verified helper processes are not included.");

        // Phase 5D.2: the census runs every 30 s in steady state, so its CPU is the average over its own window.
        lab.At += ResourceSampler.DefaultCensusInterval;
        lab.Counters[20] = lab.Counters[20] with { CpuTime = TimeSpan.FromSeconds(6) };
        Assert(lab.Sample().Census.AdditionalRows.Single(row => row.ProcessId == 20).CpuPercentOfMachine == 5,
            "L1: census processes get CPU deltas over the census window (6 s of CPU in 30 s on 4 processors = 5 %).");

        lab.TreeThrows = true;
        lab.At += ResourceSampler.DefaultCensusInterval;
        Assert(lab.Sample() is { Census.Status: ProcessCensusStatus.Failed, Application.Processes: 5, CensusFreshness: CensusFreshness.Measured },
            "L1: a failed process snapshot is reported as a failed census and changes no total.");
        Assert(new Lab().Sample().Census.Status == ProcessCensusStatus.NotConfigured, "L1: without a tree reader the census is not configured.");

        var many = new Lab(census: true);
        many.P(1, null, MonitoredProcessKind.Host, 1, created: many.FileTime - 1000 * TimeSpan.TicksPerSecond);
        many.Tree = [.. Enumerable.Range(100, 300).Select(pid => new ProcessTreeEntry(pid, 1))];
        foreach (int pid in Enumerable.Range(100, 300)) many.Counter(pid, 1, many.FileTime - TimeSpan.TicksPerSecond);
        Assert(many.Sample().Census.AdditionalRows.Length == ResourceSampler.MaximumAdditionalProcesses,
            "L1: the census is bounded.");
    }

    // ------------------------------------------------------------------ I1, I2, I4

    private static void TestPressureIsNullable()
    {
        var lab = new Lab(system: true);
        lab.P(1, null, MonitoredProcessKind.Host, 1);
        lab.System = new(1000, 900, 0, 0, 10, false, PhysicalAvailable: true, CommitAvailable: false);
        ResourceSnapshot unknown = lab.Sampler.Sample();
        Assert(unknown.Pressure is null && unknown.Attribution!.Pressure is null,
            "I1 (audit pressure-unknown-normal): unknown Windows memory pressure is null in both snapshot shapes, never Normal.");
        lab.System = new(1000, 900, 100, 1000, 10, false);
        Assert(lab.Sampler.Sample().Pressure == MemoryPressure.Normal, "I1: full telemetry still classifies Normal.");
    }

    private static void TestIncidentIdentity()
    {
        var journal = new BrowserProcessFailureJournal();
        Guid session = Guid.NewGuid(), environment = Guid.NewGuid();
        for (int i = 0; i < BrowserProcessFailureJournal.Capacity + 3; i++)
            journal.Record(Epoch.AddSeconds(i), "p", session, environment, CoreWebView2ProcessFailedKind.RenderProcessExited);
        ImmutableArray<BrowserProcessFailure> entries = journal.Snapshot();
        Assert(entries.Length == BrowserProcessFailureJournal.Capacity && entries[0].Sequence == 4 && entries[^1].Sequence == 35
               && journal.TotalRecorded == 35 && entries.Select(entry => entry.Sequence).Distinct().Count() == entries.Length,
            "I2: incidents carry a unique increasing sequence even after the bounded journal drops old ones.");

        var lab = new Lab();
        lab.P(1, null, MonitoredProcessKind.Host, 1);
        Guid env = lab.Account("p", "g");
        lab.P(2, env, MonitoredProcessKind.Browser, 1);
        Guid current = lab.Sessions.Single().SessionId;
        lab.Journal.Record(DateTimeOffset.UtcNow.AddDays(-3), "p", Guid.NewGuid(), Guid.NewGuid(), CoreWebView2ProcessFailedKind.GpuProcessExited);
        var summary = new ResourceSummary();
        summary.Apply(lab.Sampler.Sample(), 4);
        BrowserProcessFailure old = lab.Journal.Snapshot()[0];
        Assert(!summary.ProcessFailureIsCurrent && summary.ProcessFailureText.StartsWith("Process incident in an earlier session, ", StringComparison.Ordinal)
               && summary.ProcessFailureText.Contains(ResourceSummary.IncidentTime(old.At, UiText.Instance.Culture), StringComparison.Ordinal)
               && ResourceSummary.IncidentTime(old.At, UiText.Instance.Culture) != old.At.ToLocalTime().ToString("t", UiText.Instance.Culture),
            "I2: an incident of an earlier session generation is labelled as earlier and dated.");
        lab.Journal.Record(DateTimeOffset.UtcNow, "p", current, env, CoreWebView2ProcessFailedKind.RenderProcessUnresponsive);
        summary.Apply(lab.Sampler.Sample(), 4);
        Assert(summary.ProcessFailureIsCurrent && summary.ProcessFailureText.StartsWith("Latest process incident at ", StringComparison.Ordinal)
               && lab.Sample().RecentFailures.Length == 2,
            "I2: a current generation's incident is shown as latest; history is kept.");
    }

    private static void TestPidReuseRace()
    {
        // Reused after enumeration: detected by creation time.
        var lab = new Lab(census: true);
        lab.P(1, null, MonitoredProcessKind.Host, 1, created: lab.FileTime - 100 * TimeSpan.TicksPerSecond);
        Guid env = lab.Account("p", "g");
        lab.P(2, env, MonitoredProcessKind.Browser, 10, created: lab.FileTime - 50 * TimeSpan.TicksPerSecond, observedBefore: lab.FileTime);
        lab.Counter(2, 777, lab.FileTime + 5);
        lab.Tree = [new(2, 1), new(21, 2)];
        lab.Counter(21, 9, lab.FileTime - 10 * TimeSpan.TicksPerSecond);
        AttributedResourceSnapshot after = lab.Sample();
        Assert(after.Processes.Single(row => row.ProcessId == 2).ReadStatus == ProcessReadStatus.Replaced
               && after.Application.PrivateWorkingSet.Value == 1 && after.Census.AdditionalRows.IsEmpty,
            "I4: a PID reused after enumeration is not measured and cannot anchor helper processes.");

        // A WebView2-reported PID that failed instance verification is never re-counted by the census.
        var replaced = new Lab(census: true);
        replaced.P(1, null, MonitoredProcessKind.Host, 1, created: replaced.FileTime - 100 * TimeSpan.TicksPerSecond);
        Guid account = replaced.Account("p", "g");
        replaced.P(2, account, MonitoredProcessKind.Browser, 10, created: replaced.FileTime - 50 * TimeSpan.TicksPerSecond);
        replaced.P(3, account, MonitoredProcessKind.Renderer, 10, created: replaced.FileTime - 5 * TimeSpan.TicksPerSecond,
            observedBefore: replaced.FileTime - 10 * TimeSpan.TicksPerSecond);
        replaced.Tree = [new(2, 1), new(3, 2)];
        AttributedResourceSnapshot verified = replaced.Sample();
        Assert(verified.Processes.Single(row => row.ProcessId == 3).ReadStatus == ProcessReadStatus.Replaced
               && verified.Census.AdditionalRows.IsEmpty,
            "I4: a reported process whose instance failed verification is not counted again as an additional process.");

        // Reused before enumeration (the SDK list was already out of date): counters cannot tell; the census can.
        var stale = new Lab(census: true);
        stale.P(1, null, MonitoredProcessKind.Host, 1, created: stale.FileTime - 100 * TimeSpan.TicksPerSecond);
        Guid owner = stale.Account("p", "g");
        stale.P(2, owner, MonitoredProcessKind.Browser, 10, created: stale.FileTime - 50 * TimeSpan.TicksPerSecond);
        stale.P(3, owner, MonitoredProcessKind.Renderer, 10, created: stale.FileTime - 2 * TimeSpan.TicksPerSecond);
        stale.Tree = [new(2, 1), new(3, 999)];
        AttributedResourceSnapshot raced = stale.Sample();
        Assert(raced.Processes.Single(row => row.ProcessId == 3).ReadStatus == ProcessReadStatus.Read
               && raced.Census is { SdkProcesses: 2, SdkProcessesInTree: 1 },
            "I4: a PID reused before enumeration is indistinguishable by counters; the census exposes it as outside the host's tree.");
    }

    // ------------------------------------------------------------------ seeded randomized topologies (audit 5C)

    private static void TestRandomTopologies(int seed, int iterations)
    {
        var rng = new Random(seed);
        var violations = new Dictionary<string, int>();
        void Bad(string key) => violations[key] = violations.GetValueOrDefault(key) + 1;
        SessionState[] states = [SessionState.Running, SessionState.Running, SessionState.Running, SessionState.Starting,
            SessionState.Faulted, SessionState.Stopping];
        MonitoredProcessKind[] kinds = [MonitoredProcessKind.Browser, MonitoredProcessKind.Renderer, MonitoredProcessKind.Gpu, MonitoredProcessKind.Utility];

        for (int iteration = 0; iteration < iterations; iteration++)
        {
            var s = new Lab();
            var envs = new List<Guid>();
            for (int e = rng.Next(0, 7); e > 0; e--)
            {
                Guid id = s.Env(rng.Next(0, 3), rng.NextDouble() < 0.85);
                envs.Add(id);
                for (int o = rng.Next(0, 3); o > 0; o--)
                    s.Owner($"p{e}-{o}", $"g{rng.Next(0, 3)}", id, states[rng.Next(states.Length)],
                        rng.NextDouble() < 0.5 ? SessionPresence.Visible : SessionPresence.Background, rng.NextDouble() < 0.1);
            }
            for (int o = rng.Next(0, 2); o > 0; o--) s.Owner($"loose{o}", $"g{rng.Next(0, 3)}", null, states[rng.Next(states.Length)]);
            Guid stranger = Guid.NewGuid();
            s.Processes.Add(new(1, MonitoredProcessKind.Host, null));
            s.Counters[1] = new(500, 250, s.FileTime - TimeSpan.TicksPerSecond, TimeSpan.Zero);
            int pids = rng.Next(0, 18);
            for (int pid = 2; pid < pids + 2; pid++)
            {
                int claims = rng.NextDouble() < 0.15 ? 2 : 1;
                for (int c = 0; c < claims; c++)
                {
                    double pick = rng.NextDouble();
                    Guid? env = pick < 0.1 ? null : pick < 0.15 ? stranger : envs.Count == 0 ? null : envs[rng.Next(envs.Count)];
                    s.Processes.Add(new(pid, kinds[rng.Next(kinds.Length)], null, env, rng.NextDouble() < 0.05 ? s.FileTime : null));
                }
                if (rng.NextDouble() < 0.03) s.Processes.Add(new(pid, MonitoredProcessKind.Host, null));
                double counter = rng.NextDouble();
                long created = rng.NextDouble() < 0.05 ? s.FileTime + 10 : s.FileTime - TimeSpan.TicksPerSecond;
                if (counter < 0.08) continue;
                s.Counters[pid] = new(counter < 0.13 ? null : rng.Next(1, 1000), counter < 0.2 ? null : rng.Next(1, 1000), created, TimeSpan.Zero);
            }

            AttributedResourceSnapshot a = s.Sample();
            static long V(ResourceMetric<long> m) => m.Value ?? 0;
            if (a.Processes.Select(p => p.ProcessId).Distinct().Count() != a.Processes.Length) Bad("I1 duplicate process rows");
            if (a.Application.Processes != a.Host.Processes + a.Browser.Processes) Bad("I2 app != host + browser");
            if (a.Browser.Processes != a.Processes.Count(p => p.Ownership == ResourceOwnership.Account) + a.Shared.Processes + a.Unattributed.Processes)
                Bad("I2b browser != account + shared + unattributed");
            foreach (Func<ResourceUsage, ResourceMetric<long>> metric in new Func<ResourceUsage, ResourceMetric<long>>[] { u => u.PrivateWorkingSet, u => u.PrivateCommit })
            {
                long games = a.Games.Sum(g => V(metric(g.Usage)));
                if (V(metric(a.Application)) != V(metric(a.Host)) + games + V(metric(a.Shared)) + V(metric(a.Unattributed))) Bad("I3 value reconciliation");
                if (metric(a.Application).Measured != metric(a.Host).Measured + a.Games.Sum(g => metric(g.Usage).Measured)
                    + metric(a.Shared).Measured + metric(a.Unattributed).Measured) Bad("I3b measured reconciliation");
                long accounts = a.Accounts.Where(r => a.Environments.Any(e => e.Environment.EnvironmentId == r.Session.EnvironmentId
                    && e.Ownership == ResourceOwnership.Account)).Sum(r => V(metric(r.Usage)));
                if (accounts != games) Bad("I5 exclusive accounts != games");
                foreach (ResourceUsage usage in new[] { a.Application, a.Host, a.Browser, a.Shared, a.Unattributed }
                             .Concat(a.Accounts.Select(r => r.Usage)).Concat(a.Games.Select(g => g.Usage)))
                {
                    ResourceMetric<long> m = metric(usage);
                    if (m.Quality == ResourceQuality.Complete && m.Measured != m.Observed) Bad("I6 complete but unmeasured");
                    if (m.Value is null && m.Measured != 0) Bad("I7 null value with measurements");
                    if (m.Measured > m.Observed) Bad("I7b measured > observed");
                    if (m.Value is not null && m.Measured == 0 && m.Observed > 0) Bad("I7c value without measurement");
                }
            }
            foreach (ResourceAccountRow row in a.Accounts)
            {
                ResourceEnvironmentRow? env = a.Environments.SingleOrDefault(e => e.Environment.EnvironmentId == row.Session.EnvironmentId);
                bool exclusive = env?.Ownership == ResourceOwnership.Account;
                if (!exclusive && (row.Usage.PrivateWorkingSet.Value is not null || row.Usage.Processes > 0)) Bad("I4 shared bytes split to account");
                // Phase 5D.1: coverage is decided from the account's own environment only.
                bool local = exclusive && env!.Environment.Discovered && env.OverlappingProcesses == 0
                    && (row.Session.State != SessionState.Running || env.Usage.Processes > 0);
                if ((row.AttributionQuality == ResourceQuality.Complete) != local) Bad("I13 account quality is not local");
            }
            foreach (ResourceGameRow game in a.Games)
                if ((game.AttributionQuality == ResourceQuality.Complete) != a.Accounts.Where(r => r.Session.GameId == game.GameId)
                        .All(r => r.AttributionQuality == ResourceQuality.Complete)) Bad("I14 game quality is not from its accounts");
            foreach (ResourceProcessRow row in a.Processes.Where(p => p.Ownership == ResourceOwnership.Account))
            {
                var env = s.Environments.SingleOrDefault(e => e.EnvironmentId == row.EnvironmentId);
                var owners = s.Sessions.Where(o => o.EnvironmentId == row.EnvironmentId).ToArray();
                if (env is null || env.LeaseCount != 1 || owners.Length != 1 || owners[0].SharedStorage) Bad("I9 unverified account ownership");
                if (s.Processes.Where(p => p.ProcessId == row.ProcessId).Select(p => p.EnvironmentId).Distinct().Count() != 1) Bad("I9b multi-claim attributed");
            }
            if (a.Processes.Any(p => p.ReadStatus != ProcessReadStatus.Read && (p.PrivateWorkingSetBytes is not null || p.PrivateCommitBytes is not null)))
                Bad("I10 unread process carries counters");
            if (a.Processes.Any(p => p.ProcessId == 1 && p.Ownership != ResourceOwnership.Host)) Bad("I11 host stolen");
            int running = s.Sessions.Count(o => o.State == SessionState.Running);
            if (a.Sessions.Running != running || a.Sessions.Visible + a.Sessions.Background != running) Bad("I12 session counts");
            if (a.Games.Sum(g => g.Sessions.Running) != a.Sessions.Running) Bad("I12b game counts != global");
            if (a.TopologyComplete != a.Coverage.IsComplete) Bad("I15 coverage flag disagrees");
        }

        Assert(violations.Count == 0, $"Seed {seed}: {iterations} random topologies satisfy 20 structural invariants " +
            (violations.Count == 0 ? "(no violations)." : "VIOLATIONS: " + string.Join("; ", violations.Select(v => $"{v.Key} x{v.Value}"))));
    }

    // ------------------------------------------------------------------ L4

    private static async Task TestSubscriberIsolationAsync()
    {
        var lab = new Lab();
        lab.P(1, null, MonitoredProcessKind.Host, 10);
        using var monitor = new ResourceMonitor(lab.Sampler, Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(5), 24);
        int before = 0, after = 0;
        monitor.Sampled += (_, _) => before++;
        EventHandler<ResourceSnapshot> faulty = (_, _) => throw new InvalidOperationException("synthetic-secret-token");
        monitor.Sampled += faulty;
        monitor.Sampled += (_, _) => after++;
        for (int i = 0; i < 3; i++) Assert(await monitor.SampleAsync() is not null, $"L4: sample {i + 1} is published despite a throwing subscriber.");
        Assert(before == 3 && after == 3 && monitor.History.Count == 3,
            "L4: a throwing subscriber does not stop the subscribers after it, and sampling continues.");
        ResourceMonitorFault fault = monitor.Faults.Single();
        bool privacy = typeof(ResourceMonitorFault).GetProperties().Where(p => p.PropertyType == typeof(string))
            .All(p => !((string)p.GetValue(fault)!).Contains("secret", StringComparison.Ordinal));
        Assert(fault is { Source: ResourceMonitorFaultSource.SampledSubscriber, ExceptionType: "InvalidOperationException", Occurrences: 3 } && privacy,
            "L4: repeated failures coalesce into one bounded record with type names only, never the exception message.");

        monitor.Sampled -= faulty;
        await monitor.SampleAsync();
        Assert(before == 4 && monitor.Faults.Single().Occurrences == 3, "L4: a removed subscriber is no longer called.");

        // A window-like subscriber detaches itself when closed.
        var window = new FakeWindow(monitor);
        await monitor.SampleAsync();
        window.Close();
        await monitor.SampleAsync();
        Assert(window.Received == 1, "L4: a subscriber detached on window closure receives nothing afterwards.");

        Type[] types = [typeof(ArgumentException), typeof(FormatException), typeof(NotSupportedException), typeof(KeyNotFoundException),
            typeof(IndexOutOfRangeException), typeof(NullReferenceException), typeof(TimeoutException), typeof(DivideByZeroException),
            typeof(OverflowException), typeof(RankException), typeof(ArrayTypeMismatchException), typeof(InvalidCastException),
            typeof(NotImplementedException), typeof(PlatformNotSupportedException), typeof(UnauthorizedAccessException),
            typeof(ApplicationException), typeof(MemberAccessException), typeof(ArithmeticException), typeof(TypeLoadException), typeof(System.IO.IOException)];
        int next = 0;
        EventHandler<ResourceSnapshot> varied = (_, _) => throw (Exception)Activator.CreateInstance(types[next++ % types.Length])!;
        monitor.Sampled += varied;
        for (int i = 0; i < types.Length * 3; i++) await monitor.SampleAsync();
        monitor.Sampled -= varied;
        Assert(monitor.Faults.Count == ResourceMonitor.FaultCapacity && monitor.DroppedFaults > 0 && before == 6 + types.Length * 3,
            "L4: many distinct failures stay bounded (excess is counted, not stored) and valid subscribers keep receiving.");

        using var disposing = new ResourceMonitor(lab.Sampler, Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(5), 24);
        bool second = false;
        disposing.Sampled += (_, _) => disposing.Dispose();
        disposing.Sampled += (_, _) => second = true;
        ResourceSnapshot? published = await disposing.SampleAsync();
        Assert(!second && disposing.Latest is null && disposing.History.Count == 0 && published is not null && disposing.Faults.Count == 0,
            "L4: disposing the monitor during notification stops the remaining notifications without an error.");
    }

    private static async Task TestTimerAndMeasurementIsolationAsync()
    {
        var lab = new Lab();
        lab.P(1, null, MonitoredProcessKind.Host, 10);
        Guid duplicate = Guid.NewGuid();
        lab.Environments.Add(new(duplicate, 1, true));
        lab.Environments.Add(new(duplicate, 1, true)); // a defect inside measurement (duplicate key)
        using var monitor = new ResourceMonitor(lab.Sampler, Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(5), 24);
        Assert(await monitor.SampleAsync() is null && monitor.Faults.Single() is { Source: ResourceMonitorFaultSource.Measurement, Occurrences: 1 }
               && !monitor.IsSampling,
            "L4: a measurement defect is contained and recorded; the monitor is ready for the next tick.");
        lab.Environments.RemoveAt(1);
        Assert(await monitor.SampleAsync() is not null, "L4: sampling resumes after a measurement defect.");

        int ticks = 0;
        monitor.Ticked += (_, _) => throw new InvalidOperationException("synthetic");
        monitor.Ticked += (_, _) => ticks++;
        MethodInfo tick = typeof(ResourceMonitor).GetMethod("OnTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        int published = monitor.History.Count;
        tick.Invoke(monitor, [null, EventArgs.Empty]);
        for (int wait = 0; wait < 200 && monitor.History.Count == published; wait++) await Task.Delay(10);
        Assert(ticks == 1 && monitor.History.Count == published + 1
               && monitor.Faults.Any(f => f is { Source: ResourceMonitorFaultSource.TickedSubscriber, ExceptionType: "InvalidOperationException" }),
            "L4: the timer callback isolates a throwing tick subscriber and still samples.");
    }

    private sealed class FakeWindow
    {
        private readonly ResourceMonitor _monitor;
        internal int Received { get; private set; }
        internal FakeWindow(ResourceMonitor monitor) { _monitor = monitor; _monitor.Sampled += OnSampled; }
        private void OnSampled(object? sender, ResourceSnapshot snapshot) => Received++;
        internal void Close() => _monitor.Sampled -= OnSampled;
    }

    // ------------------------------------------------------------------ fixture

    internal sealed class Lab : IResourceTopologySource, IProcessCounterReader, IProcessTreeReader, ISystemMemoryReader
    {
        internal DateTimeOffset At = Epoch;
        internal readonly List<ResourceSessionOwner> Sessions = [];
        internal readonly List<ResourceEnvironmentDiscovery> Environments = [];
        internal readonly List<MonitoredProcess> Processes = [];
        internal readonly Dictionary<int, ProcessCounters> Counters = [];
        internal readonly HashSet<int> ReadPids = [];
        internal readonly BrowserProcessFailureJournal Journal = new();
        internal List<ProcessTreeEntry>? Tree = [];
        internal bool TreeThrows;
        internal bool DiscoveryThrows;
        internal SystemMemoryInfo? System;
        internal readonly ResourceSampler Sampler;

        internal Lab(bool census = false, bool system = false) =>
            Sampler = new(this, this, system ? this : null, clock: () => At, logicalProcessors: 4, processTree: census ? this : null);

        internal long FileTime => At.UtcDateTime.ToFileTimeUtc();
        internal AttributedResourceSnapshot Sample() => Sampler.Sample().Attribution!;
        public IReadOnlyList<MonitoredProcess> Discover() => DiscoveryThrows ? throw new InvalidOperationException("discovery") : Processes.ToArray();
        public (IReadOnlyList<MonitoredProcess>, ResourceTopology) DiscoverTopology() =>
            (Discover(), new([.. Environments], [.. Sessions], Journal.Snapshot()));

        public ProcessCounters? TryRead(int processId)
        {
            ReadPids.Add(processId);
            return Counters.GetValueOrDefault(processId);
        }

        internal Action? TreeHook;
        public IReadOnlyList<ProcessTreeEntry>? TryReadTree()
        {
            TreeReads++;
            TreeHook?.Invoke();
            return TreeThrows ? throw new InvalidOperationException("tree") : Tree;
        }
        internal int TreeReads;
        SystemMemoryInfo? ISystemMemoryReader.TryRead() => System;

        internal Guid Env(int leases = 1, bool discovered = true)
        {
            Guid id = Guid.NewGuid();
            Environments.Add(new(id, leases, discovered, discovered ? null : "COMException"));
            return id;
        }

        internal void Owner(string profile, string game, Guid? env, SessionState state = SessionState.Running,
            SessionPresence presence = SessionPresence.Visible, bool shared = false) =>
            Sessions.Add(new(profile, game, Guid.NewGuid(), env, state, presence, shared));

        internal Guid Account(string profile, string game, SessionState state = SessionState.Running, SessionPresence presence = SessionPresence.Visible)
        {
            Guid env = Env();
            Owner(profile, game, env, state, presence);
            return env;
        }

        internal void SetState(string profile, SessionState state)
        {
            int index = Sessions.FindIndex(owner => owner.ProfileId == profile);
            Sessions[index] = Sessions[index] with { State = state };
        }

        internal void P(int pid, Guid? env, MonitoredProcessKind kind, long workingSet, long? created = null, long? observedBefore = null)
        {
            Processes.Add(new(pid, kind, null, env, observedBefore));
            Counter(pid, workingSet, created ?? FileTime - 60 * TimeSpan.TicksPerSecond);
        }

        internal void Counter(int pid, long workingSet, long created) => Counters[pid] = new(workingSet * 2, workingSet, created, TimeSpan.Zero);
        internal void SetCpu(int pid, int seconds) => Counters[pid] = Counters[pid] with { CpuTime = TimeSpan.FromSeconds(seconds) };
    }
}
