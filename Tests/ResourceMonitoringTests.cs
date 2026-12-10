using System.Collections.Immutable;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using PokeQuad.Library;
using PokeQuad.Resources;
using PokeQuad.Sessions;
using static DynamicSessionTests;

internal static class ResourceMonitoringTests
{
    private static readonly DateTimeOffset Epoch = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    internal static void Run()
    {
        TestAttribution();
        TestUnverifiedClaims();
        TestLifecycleRaces();
        TestUnavailableCounters();
        TestFailures();
        foreach (int count in new[] { 8, 12, 16 }) TestManyAccounts(count);
        SingleThreadContext.Run(TestCancellationAndPublicationAsync);
        Console.WriteLine("Phase 5B resource monitoring tests passed.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS: {message}");
    }

    private static void TestAttribution()
    {
        var source = new Fixture();
        Guid a = source.Environment("p-a", "game-red");
        Guid b = source.Environment("p-b", "game-red", SessionPresence.Background);
        Guid shared = source.Environment("p-c", "game-blue", shared: true);
        source.AddOwner(shared, "p-d", "game-blue", SessionPresence.Background);
        Guid unknown = source.UnownedEnvironment();
        source.Add(1, null, MonitoredProcessKind.Host, 100);
        source.Add(2, a, MonitoredProcessKind.Browser, 200);
        source.Add(2, a, MonitoredProcessKind.Browser, 200); // duplicate in one group
        source.Add(3, b, MonitoredProcessKind.Renderer, 300);
        source.Add(4, a, MonitoredProcessKind.Gpu, 400);
        source.Add(4, b, MonitoredProcessKind.Renderer, 400); // cross-group overlap with conflicting kinds
        source.Add(5, shared, MonitoredProcessKind.Renderer, 500);
        source.Add(6, unknown, MonitoredProcessKind.Utility, 600);
        source.Add(7, null, MonitoredProcessKind.Other, 700);
        source.AddOwner(null, "starting", "game-red", SessionPresence.Visible, state: SessionState.Starting);
        source.AddOwner(null, "faulted", "game-red", SessionPresence.Background, state: SessionState.Faulted);
        source.AddOwner(null, "stopping", "game-red", SessionPresence.Visible, state: SessionState.Stopping);
        AttributedResourceSnapshot snapshot = source.Sample();
        Assert(snapshot.Host.PrivateWorkingSet.Value == 100 && snapshot.Host.PrivateCommit.Value == 200,
            "The host has independent physical and commit metrics.");
        Assert(snapshot.Browser.BrowserProcesses == 6 && snapshot.Application.Processes == 7 && source.ReadCalls == 7,
            "The sampler reads each unique PID once.");
        Assert(snapshot.Environments.Single(row => row.Environment.EnvironmentId == a) is { OverlappingProcesses: 1, Usage.Processes: 1 },
            "An overlapping PID has no duplicate environment total.");
        Assert(snapshot.Accounts.Single(row => row.Session.ProfileId == "p-a") is { Usage.PrivateWorkingSet.Value: 200, AttributionQuality: ResourceQuality.Partial },
            "An exclusive lease receives its observed PID once and declares incomplete overlap.");
        Assert(snapshot.Accounts.Single(row => row.Session.ProfileId == "p-b").Usage.PrivateCommit.Value == 600,
            "Background accounts retain ownership.");
        Assert(snapshot.Accounts.Where(row => row.Session.GameId == "game-blue").All(row => row.Usage.PrivateWorkingSet.Value is null),
            "Shared bytes are never divided into per-account numbers.");
        Assert(snapshot.Processes.Single(row => row.ProcessId == 4) is { Ownership: ResourceOwnership.Shared, EnvironmentId: null, Kind: MonitoredProcessKind.Other },
            "A cross-group PID has one shared row and an ambiguous process type.");
        Assert(snapshot.Shared.PrivateWorkingSet.Value == 900 && snapshot.Unattributed.PrivateWorkingSet.Value == 1300,
            "Shared and unowned bytes are accounted for separately.");
        ResourceGameRow game = snapshot.Games.Single(group => group.GameId == "game-red");
        Assert(game.Usage.PrivateWorkingSet.Value == 500 && game.Usage.PrivateCommit.Value == 1000
            && game.Sessions == new RunningResourceSessions(2, 1, 1)
            && game.AttributionQuality == ResourceQuality.Partial, "Game groups sum exclusive accounts and count running visibility only.");
        Assert(snapshot.Sessions == new RunningResourceSessions(4, 2, 2), "Global session counts exclude starting, stopping and faulted sessions.");
        Assert(snapshot.Application.PrivateCommit.Value == snapshot.Host.PrivateCommit.Value + game.Usage.PrivateCommit.Value
            + snapshot.Shared.PrivateCommit.Value + snapshot.Unattributed.PrivateCommit.Value,
            "Host, attributed games, shared and unowned commit reconcile with the application total.");
        Assert(snapshot.Application.PrivateWorkingSet.Value == 2800, "Physical metrics reconcile independently of commit.");
    }

    private static void TestUnverifiedClaims()
    {
        var source = new Fixture();
        Guid verified = source.Environment("p", "g");
        source.Add(2, verified, MonitoredProcessKind.Browser, 20);
        source.Add(2, null, MonitoredProcessKind.Browser, 20);
        source.Add(3, null, MonitoredProcessKind.Host, 5);
        source.Add(3, verified, MonitoredProcessKind.Other, 5);

        AttributedResourceSnapshot sample = source.Sample();
        Assert(sample.Unattributed.PrivateWorkingSet.Value == 20 && sample.Host.PrivateWorkingSet.Value == 5
            && sample.Accounts.Single() is { Usage.PrivateWorkingSet.Value: null, AttributionQuality: ResourceQuality.Unavailable }
            && sample.Games.Single().Usage.PrivateWorkingSet.Value is null,
            "An unverified claim cannot inherit account ownership and host claims cannot be stolen.");
        source.Environments.Clear();
        Assert(!source.Sample().TopologyComplete, "A running account with a vanished lease cannot imply complete coverage.");
    }

    private static void TestLifecycleRaces()
    {
        var source = new Fixture();
        Guid first = source.Environment("profile", "game");
        source.Add(11, first, MonitoredProcessKind.Renderer, 123);
        Assert(source.Sample().Processes.Single().CpuPercentOfMachine is null, "The first observation cannot supply a CPU delta.");
        source.At += TimeSpan.FromSeconds(5);
        source.SetCpu(11, 2);
        Assert(source.Sample().Games.Single().Usage.CpuPercentOfMachine.Value == 10,
            "CPU uses the measured interval and all four logical processors.");

        source.At += TimeSpan.FromSeconds(5);
        source.SetCpu(11, 1);
        Assert(source.Sample().Processes.Single().CpuPercentOfMachine is null, "A backwards CPU counter is unavailable.");
        source.At -= TimeSpan.FromSeconds(10);
        Assert(source.Sample().Processes.Single().CpuPercentOfMachine is null, "A backwards test clock invalidates the interval.");
        source.At = Epoch.AddSeconds(20);
        source.Processes[0] = source.Processes[0] with { ObservedBeforeFileTime = source.FileTime };
        source.Counters[11] = new(777, 666, source.FileTime + 10, TimeSpan.FromSeconds(1));
        Assert(source.Sample() is { Application.PrivateCommit.Value: null } raced
            && raced.Processes.Single().ReadStatus == ProcessReadStatus.Replaced,
            "A PID recycled after enumeration cannot inherit the former renderer's memory.");
        source.At += TimeSpan.FromSeconds(5);
        source.Processes[0] = source.Processes[0] with { ObservedBeforeFileTime = source.FileTime };
        Assert(source.Sample().Processes.Single() is { ReadStatus: ProcessReadStatus.Read, PrivateCommitBytes: 777, CpuPercentOfMachine: 5 },
            "A later discovery verifies the new process instance and counts only its own CPU.");

        Guid session = source.Sessions.Single().SessionId;
        source.Environments.Clear();
        source.Processes.Clear();
        source.Sessions.Clear();
        Guid repaired = source.Environment("profile", "game");
        source.Add(22, repaired, MonitoredProcessKind.Renderer, 345);
        Assert(source.Sample().Accounts.Single() is { Session.ProfileId: "profile", Usage.PrivateWorkingSet.Value: 345 } row
            && row.Session.SessionId != session && repaired != first, "Repair retains the profile ID and replaces session and environment generations.");
        source.Counters.Remove(22);
        Assert(source.Sample() is { Application.PrivateWorkingSet.Quality: ResourceQuality.Unavailable } exited
            && exited.Processes.Single().ReadStatus == ProcessReadStatus.Unavailable,
            "An exit between discovery and read is visible without reporting zero.");
        source.Environments.Clear();
        source.Sessions.Clear();
        source.Processes.Clear();
        Assert(source.Sample() is { Browser.Processes: 0, Browser.PrivateWorkingSet.Value: 0, Sessions.Running: 0 },
            "Closed or failed-to-start sessions leave no process rows.");
    }

    private static void TestUnavailableCounters()
    {
        var source = new Fixture();
        Guid id = source.Environment("p", "g");
        source.Add(8, id, MonitoredProcessKind.Browser, 0);
        source.Add(9, null, MonitoredProcessKind.Host, 0);
        source.Counters[8] = new(1000, null, source.FileTime, TimeSpan.Zero);
        source.Counters[9] = new(0, -123, source.FileTime, TimeSpan.Zero);
        Assert(source.Sample() is { Application.PrivateWorkingSet.Value: null, Application.PrivateCommit.Value: 1000,
            Host.PrivateCommit.Value: 0, Host.PrivateCommit.Quality: ResourceQuality.Complete } missing
            && missing.Processes.All(row => row.WorkingSetCounter == WorkingSetCounter.Unavailable),
            "Commit-only and invalid working-set values never become physical RAM.");
        var displayed = new ResourceSummary();
        displayed.Apply(source.Sampler.Sample(), 4);
        Assert(!displayed.HasRamBar && displayed.Ram == "Unavailable" && displayed.Commit != "Unavailable",
            "The resource summary shows unavailable private working set independently of commit.");
        source.Counters[9] = new(null, 0, source.FileTime, TimeSpan.Zero);
        source.Environments.Add(new(Guid.NewGuid(), 1, false));
        AttributedResourceSnapshot partial = source.Sample();
        Assert(partial.Application.PrivateWorkingSet is { Value: 0, Measured: 1, Observed: 2, Quality: ResourceQuality.Partial }
            && partial.Application.PrivateCommit is { Value: 1000, Measured: 1, Quality: ResourceQuality.Partial }
            && !partial.TopologyComplete, "Partial samples distinguish a measured zero from absent measurements and failed discovery.");
        Assert(partial.IsFresh(source.At.AddSeconds(3), TimeSpan.FromSeconds(5))
            && !partial.IsFresh(source.At.AddSeconds(8), TimeSpan.FromSeconds(5))
            && !partial.IsFresh(source.At.AddSeconds(-1), TimeSpan.FromSeconds(5)), "Freshness handles stale and future timestamps.");
        Assert(Win32ProcessCounterReader.ReadMemory(() => (10, 5), () => throw new Exception("unexpected fallback")) == (10, 5)
            && Win32ProcessCounterReader.ReadMemory(() => null, () => 99) == (99, null)
            && Win32ProcessCounterReader.ReadMemory(() => null, () => null) == (null, null),
            "EX2 uses both counters; EX fallback only supplies private commit; two failed APIs leave both unavailable.");
        Assert(ResourceSampler.AvailablePressureOf(new(1000, 880, 980, 1000, 12, false)) == MemoryPressure.High
            && ResourceSampler.AvailablePressureOf(new(1000, 880, 0, 0, 12, false, CommitAvailable: false)) is null
            && ResourceSampler.AvailablePressureOf(new(0, 0, 0, 0, 0, true, PhysicalAvailable: false, CommitAvailable: false)) == MemoryPressure.High,
            "Commit pressure is independent of physical load and missing telemetry cannot imply normal pressure.");
    }

    private static void TestFailures()
    {
        var expected = new Dictionary<CoreWebView2ProcessFailedKind, BrowserFailureCategory>
        {
            [CoreWebView2ProcessFailedKind.BrowserProcessExited] = BrowserFailureCategory.Browser,
            [CoreWebView2ProcessFailedKind.RenderProcessExited] = BrowserFailureCategory.Renderer,
            [CoreWebView2ProcessFailedKind.RenderProcessUnresponsive] = BrowserFailureCategory.Renderer,
            [CoreWebView2ProcessFailedKind.FrameRenderProcessExited] = BrowserFailureCategory.FrameRenderer,
            [CoreWebView2ProcessFailedKind.GpuProcessExited] = BrowserFailureCategory.Gpu,
            [CoreWebView2ProcessFailedKind.UtilityProcessExited] = BrowserFailureCategory.Utility,
            [CoreWebView2ProcessFailedKind.SandboxHelperProcessExited] = BrowserFailureCategory.Other,
            [CoreWebView2ProcessFailedKind.PpapiPluginProcessExited] = BrowserFailureCategory.Other,
            [CoreWebView2ProcessFailedKind.PpapiBrokerProcessExited] = BrowserFailureCategory.Other,
            [CoreWebView2ProcessFailedKind.UnknownProcessExited] = BrowserFailureCategory.Other
        };
        foreach (CoreWebView2ProcessFailedKind kind in Enum.GetValues<CoreWebView2ProcessFailedKind>())
        {
            var (category, impact) = BrowserProcessFailureJournal.Classify(kind);
            Assert(category == expected[kind] && (impact == BrowserFailureImpact.Diagnostic) ==
                (category is not (BrowserFailureCategory.Browser or BrowserFailureCategory.Renderer)),
                $"SDK process failure {kind} has the expected category and severity.");
        }
        var journal = new BrowserProcessFailureJournal();
        Guid session = Guid.NewGuid(), environment = Guid.NewGuid();
        for (int i = 0; i < BrowserProcessFailureJournal.Capacity + 5; i++)
            journal.Record(Epoch.AddSeconds(i), "synthetic", session, environment, CoreWebView2ProcessFailedKind.GpuProcessExited);
        Assert(journal.Snapshot() is { Length: BrowserProcessFailureJournal.Capacity } entries
            && entries[0].At == Epoch.AddSeconds(5) && entries[^1].SessionId == session,
            "Only bounded, identifier-based failure records are retained.");
    }

    private static void TestManyAccounts(int count)
    {
        var source = new Fixture();
        for (int i = 0; i < count; i++)
        {
            Guid id = source.Environment($"p{i}", $"g{i % 2}", i % 2 == 0 ? SessionPresence.Visible : SessionPresence.Background);
            source.Add(i + 1, id, MonitoredProcessKind.Browser, 123);
            source.Add(i + count + 1, id, MonitoredProcessKind.Renderer, 234);
        }

        AttributedResourceSnapshot snapshot = source.Sample();
        Assert(snapshot.Accounts.Length == count && snapshot.Environments.Length == count
            && snapshot.Sessions == new RunningResourceSessions(count, count / 2, count / 2)
            && snapshot.Application.PrivateWorkingSet.Value == count * 357 && snapshot.Processes.Length == count * 2
            && snapshot.Games.All(game => game is { AttributionQuality: ResourceQuality.Complete } && game.Sessions.Running == count / 2),
            $"Synthetic {count}-account attribution has no capacity or layout assumptions.");
    }

    private static async Task TestCancellationAndPublicationAsync()
    {
        var fixture = new Fixture();
        fixture.Add(1, null, MonitoredProcessKind.Host, 0);
        fixture.Add(2, null, MonitoredProcessKind.Other, 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.OnRead = () => { started.TrySetResult(); release.Task.Wait(TimeSpan.FromSeconds(5)); };
        using var monitor = new ResourceMonitor(fixture.Sampler, Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(5), 2);
        bool published = false;
        monitor.Sampled += (_, _) => published = true;
        Task<ResourceSnapshot?> pending = monitor.SampleAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(await monitor.SampleAsync() is null && monitor.SkippedTicks == 1, "A concurrent request is skipped.");
        bool refused = await Task.Run(async () =>
        {
            try { await monitor.SampleAsync(); return false; }
            catch (InvalidOperationException) { return true; }
        });
        Assert(refused, "Off-dispatcher discovery is refused.");
        monitor.Dispose();
        release.SetResult();
        Assert(await pending is null && !published && fixture.ReadCalls == 1 && monitor.History.Count == 0,
            "Disposal skips later reads and discards unpublished snapshots.");

        fixture.OnRead = null;
        using var history = new ResourceMonitor(fixture.Sampler, Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(5), 2);
        for (int i = 0; i < 5; i++) await history.SampleAsync();
        Assert(history.History.Count == 2 && history.History[^1] == history.Latest && !history.IsSampling,
            "History remains bounded and publication completes on the owning UI thread.");
    }

    private sealed class Fixture : IResourceTopologySource, IProcessCounterReader
    {
        internal DateTimeOffset At = Epoch;
        internal List<ResourceSessionOwner> Sessions { get; } = [];
        internal List<ResourceEnvironmentDiscovery> Environments { get; } = [];
        internal List<MonitoredProcess> Processes { get; } = [];
        internal Dictionary<int, ProcessCounters> Counters { get; } = [];
        internal Action? OnRead { get; set; }
        internal int ReadCalls { get; private set; }
        internal long FileTime => At.UtcDateTime.ToFileTimeUtc();
        internal ResourceSampler Sampler { get; }

        internal Fixture() => Sampler = new(this, this, clock: () => At, logicalProcessors: 4);
        internal AttributedResourceSnapshot Sample() => Sampler.Sample().Attribution!;
        public IReadOnlyList<MonitoredProcess> Discover() => Processes.ToArray();
        public (IReadOnlyList<MonitoredProcess>, ResourceTopology) DiscoverTopology() =>
            (Discover(), new([.. Environments], [.. Sessions], ImmutableArray<BrowserProcessFailure>.Empty));

        public ProcessCounters? TryRead(int processId)
        {
            ReadCalls++;
            OnRead?.Invoke();
            return Counters.GetValueOrDefault(processId);
        }

        internal Guid UnownedEnvironment()
        {
            Guid id = Guid.NewGuid();
            Environments.Add(new(id, 1, true));
            return id;
        }

        internal Guid Environment(string profile, string game, SessionPresence presence = SessionPresence.Visible, bool shared = false)
        {
            Guid id = UnownedEnvironment();
            AddOwner(id, profile, game, presence, shared);
            return id;
        }

        internal void AddOwner(Guid? id, string profile, string game, SessionPresence presence,
            bool shared = false, SessionState state = SessionState.Running) =>
            Sessions.Add(new(profile, game, Guid.NewGuid(), id, state, presence, shared));

        internal void Add(int pid, Guid? environment, MonitoredProcessKind kind, long workingSet)
        {
            Processes.Add(new(pid, kind, null, environment));
            Counters[pid] = new(workingSet * 2, workingSet, FileTime - TimeSpan.TicksPerSecond, TimeSpan.Zero);
        }

        internal void SetCpu(int pid, int seconds) => Counters[pid] = Counters[pid] with { CpuTime = TimeSpan.FromSeconds(seconds) };
    }
}
