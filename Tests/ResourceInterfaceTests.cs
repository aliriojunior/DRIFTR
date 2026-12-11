using System.Collections.Specialized;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using PokeQuad;
using PokeQuad.Library;
using PokeQuad.Presentation;
using PokeQuad.Resources;
using PokeQuad.Sessions;
using static DynamicSessionTests;
using Lab = ResourceHardeningTests.Lab;

/// <summary>
/// DRIFTR 2.0 Phase 5D.2: the read-only Resource Manager interface and the 30-second process-census cadence.
/// Synthetic snapshots only (the Phase 5D.1 Lab fixture): no WebView2, real profile, game or network. The window test
/// builds the real <see cref="ResourceManagerWindow"/> off-screen on its own STA thread with the app's theme.
/// </summary>
internal static class ResourceInterfaceTests
{
    private const long MiB = 1L << 20;
    private static int _checks;

    internal static void Run()
    {
        UiLanguage original = UiText.Instance.Language;
        UiText.Instance.Language = UiLanguage.English;
        try
        {
            TestCensusCadence();
            TestCensusCancellation();
            TestCensusInvalidationOnReplacement();
            TestCensusStartupBatch();
            TestCensusFaultAndDiscoveryFailure();
            TestCensusTopologyIdentity();
            TestFirstSampleQuality();
            TestSelectionRestoredToCurrentRow();
            TestInvalidatedCensusNames();
            TestOverviewPresentation();
            TestGroupingAndStableIdentity();
            TestSortingAndMissingValues();
            TestSearchSelectionAndExpansion();
            TestPartialAndUnavailable();
            TestFreshness();
            TestSystemMemoryAndPressure();
            TestFaultedAccountIsolation();
            TestDiagnostics();
            TestCensusPresentation();
            TestIncidents();
            TestTrendHistory();
            TestSubscriptions();
            SingleThreadContext.Run(TestThrowingSubscriberAsync);
            TestPoliciesInert();
            TestSixteenAccountsAndLargeLibrary();
            TestLocalization();
            TestWindow();
            Console.WriteLine($"Phase 5D.2 resource interface tests passed ({_checks} checks).");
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

    // ------------------------------------------------------------------ fixtures

    private sealed class Directory : IResourceDirectory
    {
        internal readonly Dictionary<string, string> Accounts = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, ResourceGameIdentity> Games = new(StringComparer.Ordinal);
        public string? AccountName(string profileId) => Accounts.GetValueOrDefault(profileId);
        public ResourceGameIdentity? Game(string gameId) => Games.GetValueOrDefault(gameId);
        public int SessionLimit { get; set; } = 4;
        public int SavedAccounts { get; set; }
    }

    private sealed class Feed : IResourceSnapshotFeed
    {
        internal readonly List<ResourceSnapshot> Items = [];
        internal readonly List<ResourceMonitorFault> FaultList = [];
        public ResourceSnapshot? Latest => Items.Count == 0 ? null : Items[^1];
        public IReadOnlyList<ResourceSnapshot> History => Items.TakeLast(24).ToArray();
        public IReadOnlyList<ResourceMonitorFault> Faults => FaultList;
        private EventHandler<ResourceSnapshot>? _sampled;
        private EventHandler? _ticked;
        public event EventHandler<ResourceSnapshot>? Sampled { add => _sampled += value; remove => _sampled -= value; }
        public event EventHandler? Ticked { add => _ticked += value; remove => _ticked -= value; }
        internal int SampledHandlers => _sampled?.GetInvocationList().Length ?? 0;
        internal int TickedHandlers => _ticked?.GetInvocationList().Length ?? 0;
        internal void Publish(ResourceSnapshot snapshot) { Items.Add(snapshot); _sampled?.Invoke(this, snapshot); }
        internal void Tick() => _ticked?.Invoke(this, EventArgs.Empty);
    }

    private static long Seconds(Lab lab, int seconds) => lab.FileTime + seconds * TimeSpan.TicksPerSecond;

    /// <summary>
    /// Two games, three running accounts (a, b visible/background in g1; c in g2), crash-reporter-like helpers in the
    /// process tree under each browser process, and system memory. Values are in MiB.
    /// </summary>
    private static (Lab Lab, Directory Directory, Dictionary<string, Guid> Env) Fleet(bool census = true)
    {
        var lab = new Lab(census: census, system: true);
        lab.System = new SystemMemoryInfo(16L << 30, 6L << 30, 20L << 30, 40L << 30, 62, false);
        var env = new Dictionary<string, Guid>();
        lab.P(1, null, MonitoredProcessKind.Host, 150 * MiB, created: Seconds(lab, -500));
        env["a"] = lab.Account("acct-a", "game-1");
        lab.P(2, env["a"], MonitoredProcessKind.Browser, 100 * MiB, created: Seconds(lab, -400));
        lab.P(3, env["a"], MonitoredProcessKind.Renderer, 220 * MiB, created: Seconds(lab, -390));
        env["b"] = lab.Account("acct-b", "game-1", presence: SessionPresence.Background);
        lab.P(4, env["b"], MonitoredProcessKind.Browser, 80 * MiB, created: Seconds(lab, -400));
        lab.P(5, env["b"], MonitoredProcessKind.Renderer, 175 * MiB, created: Seconds(lab, -390));
        env["c"] = lab.Account("acct-c", "game-2");
        lab.P(6, env["c"], MonitoredProcessKind.Browser, 90 * MiB, created: Seconds(lab, -400));
        lab.P(7, env["c"], MonitoredProcessKind.Renderer, 300 * MiB, created: Seconds(lab, -390));
        lab.Tree = [new(2, 1), new(3, 2), new(4, 1), new(5, 4), new(6, 1), new(7, 6), new(20, 2), new(21, 4), new(22, 6)];
        lab.Counter(20, 2 * MiB, Seconds(lab, -399));
        lab.Counter(21, 2 * MiB, Seconds(lab, -399));
        lab.Counter(22, 2 * MiB, Seconds(lab, -399));
        var directory = new Directory { SessionLimit = 4, SavedAccounts = 3 };
        directory.Accounts["acct-a"] = "Aurora";
        directory.Accounts["acct-b"] = "Bastion";
        directory.Accounts["acct-c"] = "Cinder";
        directory.Games["game-1"] = new("São Paulo Idle", "SP", 1);
        directory.Games["game-2"] = new("Kingdom Clicker", "KC", 2);
        return (lab, directory, env);
    }

    /// <summary>Two samples five seconds apart with CPU: a 5 %, b 0 %, c 10 % (4 logical processors).</summary>
    private static (ResourceManagerModel Model, Feed Feed) Measured(Lab lab, Directory directory, Func<DateTimeOffset>? clock = null)
    {
        var feed = new Feed();
        var model = new ResourceManagerModel(feed, directory, clock ?? (() => lab.At));
        model.Attach();
        feed.Publish(lab.Sampler.Sample());
        lab.At += TimeSpan.FromSeconds(5);
        lab.SetCpu(3, 1);
        lab.SetCpu(7, 2);
        feed.Publish(lab.Sampler.Sample());
        return (model, feed);
    }

    private static ResourceAccountItem Row(ResourceManagerModel model, string name) => model.AllAccounts.Single(row => row.Name == name);

    private static void ReplaceEnvironment(Lab lab, string profile, Guid oldEnvironment, int browserPid, int rendererPid, int helperPid)
    {
        lab.Processes.RemoveAll(process => process.EnvironmentId == oldEnvironment);
        lab.Environments.RemoveAll(environment => environment.EnvironmentId == oldEnvironment);
        Guid replacement = lab.Env();
        int index = lab.Sessions.FindIndex(owner => owner.ProfileId == profile);
        lab.Sessions[index] = lab.Sessions[index] with { SessionId = Guid.NewGuid(), EnvironmentId = replacement };
        lab.P(browserPid, replacement, MonitoredProcessKind.Browser, 100 * MiB, created: Seconds(lab, -2));
        lab.P(rendererPid, replacement, MonitoredProcessKind.Renderer, 100 * MiB, created: Seconds(lab, -1));
        lab.Tree!.Add(new(browserPid, 1));
        lab.Tree.Add(new(rendererPid, browserPid));
        lab.Tree.Add(new(helperPid, browserPid));
        lab.Counter(helperPid, 2 * MiB, Seconds(lab, -2) + 1);
    }

    // ------------------------------------------------------------------ census cadence (owner decision)

    private static void TestCensusCadence()
    {
        var (lab, _, _) = Fleet();
        AttributedResourceSnapshot first = lab.Sample();
        Check(first is { CensusFreshness: CensusFreshness.Measured, Census: { Status: ProcessCensusStatus.Completed, Run: 1, CpuInterval: null } }
              && first.Census.MeasuredAt == first.MeasuredAt && first.CensusAge == TimeSpan.Zero && lab.Sampler.CensusRuns == 1,
            "Cadence: the first sample runs the census (initial census when monitoring starts); it has no CPU window yet.");
        for (int i = 1; i < 6; i++)
        {
            lab.At += TimeSpan.FromSeconds(5);
            AttributedResourceSnapshot cached = lab.Sample();
            Check(cached is { CensusFreshness: CensusFreshness.Cached, Census.Run: 1 } && cached.Census.MeasuredAt == first.MeasuredAt
                  && cached.CensusAge == TimeSpan.FromSeconds(5 * i) && ReferenceEquals(cached.Census, first.Census),
                $"Cadence: at +{5 * i} s the census is reused as is and reported as {5 * i} s old, never as newly measured.");
        }
        lab.At += TimeSpan.FromSeconds(5);
        AttributedResourceSnapshot second = lab.Sample();
        Check(second is { CensusFreshness: CensusFreshness.Measured, Census: { Run: 2, CpuInterval: var window } } && window == TimeSpan.FromSeconds(30)
              && lab.Sampler.CensusRuns == 2,
            "Cadence: the census runs again 30 s after the previous one, with a 30 s CPU window.");
        for (int i = 0; i < 18; i++) { lab.At += TimeSpan.FromSeconds(5); lab.Sample(); }
        Check(lab.Sampler.CensusRuns == 5 && lab.TreeReads == 5,
            "Cadence: over two minutes of 5 s samples in steady state the census runs 5 times (0, 30, 60, 90, 120 s), not 25.");
        Check(second.Application.PrivateWorkingSet.Value == first.Application.PrivateWorkingSet.Value
              && second.MeasuredAt - first.MeasuredAt == TimeSpan.FromSeconds(30),
            "Cadence: the primary snapshot interval and totals are unaffected by the census cadence.");
    }

    private static void TestCensusCancellation()
    {
        var (lab, _, _) = Fleet();
        using var cancellation = new CancellationTokenSource();
        lab.TreeHook = cancellation.Cancel;
        bool cancelled = false;
        try { lab.Sampler.Measure(lab.Sampler.Discover(), cancellation.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        lab.TreeHook = null;
        Check(cancelled && lab.Sampler.CensusRuns == 0 && lab.TreeReads == 1,
            "Cadence: a sample cancelled during the census commits no census (the run is not counted).");
        AttributedResourceSnapshot next = lab.Sample();
        Check(next is { CensusFreshness: CensusFreshness.Measured, Census.Run: 1 } && lab.Sampler.CensusRuns == 1,
            "Cadence: after a cancelled census the next sample still performs the initial census.");
    }

    private static void TestCensusInvalidationOnReplacement()
    {
        var (lab, directory, env) = Fleet();
        var feed = new Feed();
        var model = new ResourceManagerModel(feed, directory, () => lab.At);
        model.Attach();
        AttributedResourceSnapshot before = lab.Sample();
        feed.Publish(lab.Sampler.Sample());
        Check(model.CensusRows.Any(row => row.Label == "Aurora · São Paulo Idle"),
            "Census rows are named after the account whose own environment generation they belong to.");

        lab.At += TimeSpan.FromSeconds(5);
        ReplaceEnvironment(lab, "acct-a", env["a"], 40, 41, 42);
        ResourceSnapshot changed = lab.Sampler.Sample();
        feed.Publish(changed);
        AttributedResourceSnapshot invalidated = changed.Attribution!;
        Guid replacement = invalidated.Accounts.Single(row => row.Session.ProfileId == "acct-a").Session.EnvironmentId!.Value;
        Check(invalidated.CensusFreshness == CensusFreshness.Invalidated && invalidated.Census.Run == before.Census.Run
              && invalidated.Census.AdditionalRows.All(row => row.EnvironmentId != replacement)
              && invalidated.Census.AdditionalRows.Any(row => row.EnvironmentId == env["a"]),
            "Invalidation: after environment replacement the cached census is marked invalidated and keeps its own generation's identities.");
        Check(model.CensusFreshness == CensusFreshness.Invalidated && model.CensusRows.All(row => !row.Label.StartsWith("Aurora", StringComparison.Ordinal))
              && model.CensusRows.Any(row => row.Label == "A browser environment that is no longer active")
              && model.CensusStatusText.Contains("a new census is pending", StringComparison.Ordinal),
            "Invalidation: retired helper identities are never shown under the replacement account; the pending refresh is stated.");

        lab.At += TimeSpan.FromSeconds(5);
        ResourceSnapshot refreshed = lab.Sampler.Sample();
        feed.Publish(refreshed);
        AttributedResourceSnapshot after = refreshed.Attribution!;
        Check(after.CensusFreshness == CensusFreshness.Measured && after.Census.Run == before.Census.Run + 1
              && after.Census.AdditionalRows.Any(row => row.ProcessId == 42 && row.EnvironmentId == replacement)
              && after.Census.AdditionalRows.All(row => row.EnvironmentId != env["a"]),
            "Invalidation: once the new topology has settled (one unchanged sample) an early census measures the replacement.");
        Check(model.CensusRows.Any(row => row.Label == "Aurora · São Paulo Idle") && model.CensusFreshness == CensusFreshness.Measured,
            "Invalidation: after the early census the replacement's own helper is shown under the account again.");
    }

    private static void TestCensusStartupBatch()
    {
        var lab = new Lab(census: true);
        lab.P(1, null, MonitoredProcessKind.Host, 100 * MiB, created: Seconds(lab, -500));
        lab.Tree = [];
        lab.Sample();
        int pid = 10;
        for (int account = 0; account < 4; account++)
        {
            lab.At += TimeSpan.FromSeconds(5);
            Guid environment = lab.Account($"p{account}", "g");
            lab.P(pid, environment, MonitoredProcessKind.Browser, 50 * MiB, created: Seconds(lab, -1));
            lab.Tree.Add(new(pid, 1));
            Check(lab.Sample().CensusFreshness == CensusFreshness.Invalidated,
                $"Startup batch: environment {account + 1} of 4 was created; the census waits for the batch to settle.");
            pid++;
        }
        Check(lab.Sampler.CensusRuns == 1, "Startup batch: no census ran while environments were still being created.");
        lab.At += TimeSpan.FromSeconds(5);
        Check(lab.Sample().CensusFreshness == CensusFreshness.Measured && lab.Sampler.CensusRuns == 2,
            "Startup batch: one coalesced census after the batch settles (2 in total, not one per environment).");
        lab.At += TimeSpan.FromSeconds(5);
        Check(lab.Sample().CensusFreshness == CensusFreshness.Cached && lab.Sampler.CensusRuns == 2,
            "Startup batch: steady state again; the census is reused until 30 s have passed.");

        // A batch longer than the census interval still refreshes at the 30 s bound, at most once per interval.
        var slow = new Lab(census: true);
        slow.P(1, null, MonitoredProcessKind.Host, 100 * MiB, created: Seconds(slow, -500));
        slow.Tree = [];
        slow.Sample();
        for (int account = 0; account < 8; account++)
        {
            slow.At += TimeSpan.FromSeconds(5);
            Guid environment = slow.Account($"p{account}", "g");
            slow.P(100 + account, environment, MonitoredProcessKind.Browser, 50 * MiB, created: Seconds(slow, -1));
            slow.Tree.Add(new(100 + account, 1));
            slow.Sample();
        }
        Check(slow.Sampler.CensusRuns == 2, "Startup batch: a 40 s batch triggers one census at the 30 s bound, not one per change.");
    }

    private static void TestCensusFaultAndDiscoveryFailure()
    {
        var (lab, _, env) = Fleet();
        lab.Sample();
        lab.At += TimeSpan.FromSeconds(5);
        lab.Processes.RemoveAll(process => process.EnvironmentId == env["b"]);   // browser exited: empty environment
        lab.SetState("acct-b", SessionState.Faulted);
        Check(lab.Sample().CensusFreshness == CensusFreshness.Invalidated,
            "Fault: a browser process exiting changes the topology and invalidates the cached census.");
        lab.At += TimeSpan.FromSeconds(5);
        AttributedResourceSnapshot refreshed = lab.Sample();
        Check(refreshed.CensusFreshness == CensusFreshness.Measured && refreshed.Census.AdditionalRows.All(row => row.EnvironmentId != env["b"]),
            "Fault: the early census no longer reports the exited browser's helper.");

        lab.At += TimeSpan.FromSeconds(5);
        lab.DiscoveryThrows = true;
        int runs = (int)lab.Sampler.CensusRuns;
        AttributedResourceSnapshot failed = lab.Sampler.Sample().Attribution!;
        lab.DiscoveryThrows = false;
        Check(failed.CensusFreshness == CensusFreshness.Invalidated && lab.Sampler.CensusRuns == runs,
            "Discovery failure: no census runs, and the cached one is marked invalidated (topology unknown).");
    }

    /// <summary>Each part of the census topology on its own: environment set, per-environment discovery, and process instance.</summary>
    private static void TestCensusTopologyIdentity()
    {
        var (lab, _, _) = Fleet();
        lab.Sample();

        // An environment appears whose browser has not started yet: no process changes, only the environment set.
        lab.At += TimeSpan.FromSeconds(5);
        Guid starting = lab.Account("acct-d", "game-2", SessionState.Starting);
        Check(lab.Sample().CensusFreshness == CensusFreshness.Invalidated,
            "Topology: a new environment with no processes yet invalidates the cached census (the environment set is part of the topology).");
        lab.At += TimeSpan.FromSeconds(5);
        Check(lab.Sample().CensusFreshness == CensusFreshness.Measured && lab.Sampler.CensusRuns == 2,
            "Topology: once the new environment set has settled an early census runs.");

        // The same environment's list can no longer be read: the IDs are unchanged, only its discovery flag.
        lab.At += TimeSpan.FromSeconds(5);
        int index = lab.Environments.FindIndex(environment => environment.EnvironmentId == starting);
        lab.Environments[index] = lab.Environments[index] with { Discovered = false, FailureType = "COMException" };
        Check(lab.Sample().CensusFreshness == CensusFreshness.Invalidated,
            "Topology: an environment whose process list could not be read invalidates the cached census, even with the same IDs.");
        lab.At += TimeSpan.FromSeconds(5);
        lab.Environments[index] = lab.Environments[index] with { Discovered = true, FailureType = null };
        Check(lab.Sample().CensusFreshness == CensusFreshness.Cached && lab.Sampler.CensusRuns == 2,
            "Topology: when the list is readable again the topology matches the census's own, so the census is valid again without a new run.");

        // PID reuse: browser PID 2 now belongs to a different process instance (new creation time).
        lab.At += TimeSpan.FromSeconds(5);
        lab.Counter(2, 100 * MiB, Seconds(lab, -1));
        Check(lab.Sample().CensusFreshness == CensusFreshness.Invalidated,
            "Topology: a browser PID reused by a new process instance (same PID, new creation time) invalidates the cached census.");
    }

    /// <summary>On the very first sample there is no CPU window; that is not a partial measurement.</summary>
    private static void TestFirstSampleQuality()
    {
        var (lab, directory, _) = Fleet();
        var feed = new Feed();
        var model = new ResourceManagerModel(feed, directory, () => lab.At);
        model.Attach();
        feed.Publish(lab.Sampler.Sample());
        Check(model.AllAccounts.Count == 3 && model.AllAccounts.All(row => row.Quality == ResourceQuality.Complete)
              && model.AllGames.All(game => game.Quality == ResourceQuality.Complete),
            "First sample: rows with complete memory are Complete; CPU waiting for its second sample does not make them Partial.");
        model.Detach();
    }

    /// <summary>The kept selection is re-raised and points at the row object currently in the list.</summary>
    private static void TestSelectionRestoredToCurrentRow()
    {
        var (lab, directory, _) = Fleet();
        var (model, feed) = Measured(lab, directory);
        model.SelectedAccount = Row(model, "Cinder");
        model.SearchText = "aur";
        int raised = 0;
        ((System.ComponentModel.INotifyPropertyChanged)model).PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ResourceManagerModel.SelectedAccount)) raised++;
        };
        model.SearchText = string.Empty;
        Check(raised > 0 && ReferenceEquals(model.SelectedAccount, model.Accounts.Single(row => row.Name == "Cinder")),
            "Selection: when a filtered-out row returns, the selection is raised again so the list reselects that row.");

        List<ResourceSessionOwner> owners = [.. lab.Sessions];
        lab.Sessions.RemoveAll(owner => owner.ProfileId == "acct-c");
        lab.At += TimeSpan.FromSeconds(5);
        feed.Publish(lab.Sampler.Sample());
        lab.Sessions.Clear();
        lab.Sessions.AddRange(owners);
        lab.At += TimeSpan.FromSeconds(5);
        raised = 0;
        feed.Publish(lab.Sampler.Sample());
        Check(raised > 0 && ReferenceEquals(model.SelectedAccount, model.Accounts.Single(row => row.Name == "Cinder")),
            "Selection: an account that stops and runs again is reselected as the row now in the list.");
        model.Detach();
    }

    /// <summary>While invalidated, no helper row is named after an account, even when its environment is still running.</summary>
    private static void TestInvalidatedCensusNames()
    {
        var (lab, directory, env) = Fleet();
        var feed = new Feed();
        var model = new ResourceManagerModel(feed, directory, () => lab.At);
        model.Attach();
        feed.Publish(lab.Sampler.Sample());
        lab.At += TimeSpan.FromSeconds(5);
        lab.Account("acct-d", "game-2", SessionState.Starting);   // topology changes elsewhere; a, b and c are unchanged
        ResourceSnapshot changed = lab.Sampler.Sample();
        feed.Publish(changed);
        Check(changed.Attribution!.CensusFreshness == CensusFreshness.Invalidated
              && changed.Attribution.Census.AdditionalRows.Any(row => row.EnvironmentId == env["a"]),
            "Invalidated names: the fixture's cached census still lists Aurora's current environment.");
        Check(model.CensusRows.Count > 0
              && model.CensusRows.All(row => !row.Label.Contains(" · ", StringComparison.Ordinal))
              && model.CensusRows.Any(row => row.Label == "A running account's browser (matched again after the next census)")
              && model.CensusRows.All(row => row.Label != "A browser environment that is no longer active"),
            "Invalidated names: helpers are not matched to accounts while the census is invalidated, and running environments are not called retired.");
        model.Detach();
    }

    // ------------------------------------------------------------------ overview and lists

    private static void TestOverviewPresentation()
    {
        var (lab, directory, _) = Fleet();
        var feed = new Feed();
        var model = new ResourceManagerModel(feed, directory, () => lab.At);
        model.Attach();
        Check(model.State == ResourceDisplayState.Measuring && model.RamText == "—" && model.EmptyText == "Waiting for the first measurement.",
            "Before the first sample: Measuring, no figures (a placeholder, never 0).");
        feed.Publish(lab.Sampler.Sample());
        Check(model.RamText == "1.09 GiB" && model.CommitText == "2.18 GiB" && model.CpuText == "—" && model.CpuDetail == "Needs a second sample"
              && model.CpuQuality is null && model.State == ResourceDisplayState.Live,
            "First sample: private RAM and commit in binary units; CPU waits for a second sample without being called partial.");
        Check(model.Running == 3 && model.Visible == 2 && model.Background == 1 && model.CapacityText == "3 of 4"
              && model.ScopeText == "7 measured DRIFTR processes, each counted once",
            "Overview: running, visible and background sessions, the plan's capacity, and totals labelled as measured DRIFTR processes.");
        Check(model.CoverageText == "Every measured DRIFTR process was read." && model.RamDetail == "Complete",
            "Overview: complete coverage is stated per metric.");
        lab.At += TimeSpan.FromSeconds(5);
        lab.SetCpu(3, 1);
        feed.Publish(lab.Sampler.Sample());
        Check(model.CpuText == "5.0 %" && model.CpuDetail == "of all 4 logical processors" && model.CpuQuality == ResourceQuality.Complete,
            "Second sample: normalized CPU of the whole machine (1 s of CPU in 5 s on 4 processors is 5 %).");
    }

    private static void TestGroupingAndStableIdentity()
    {
        var (lab, directory, _) = Fleet();
        var (model, feed) = Measured(lab, directory);
        Check(model.Games.Count == 2 && model.Accounts.Count == 3 && model.AllGames.Single(g => g.GameId == "game-1").Accounts.Count == 2
              && model.AllGames.Single(g => g.GameId == "game-2").Accounts.Single().Name == "Cinder",
            "Grouping: accounts are grouped under their game; the flat list holds every running account once.");
        ResourceGameItem game = model.AllGames.Single(g => g.GameId == "game-1");
        Check(game is { Name: "São Paulo Idle", Initials: "SP", ColorIndex: 1, Running: 2, Visible: 1, Background: 1, RamText: "575 MiB" }
              && game.SessionsText == "2 running · 1 visible · 1 background",
            "Game row: identity, monogram, running/visible/background counts and attributed private RAM.");
        ResourceAccountItem aurora = Row(model, "Aurora");
        Check(aurora is { GameName: "São Paulo Idle", LifecycleText: "Running", PresenceText: "Visible", RamText: "320 MiB", CommitText: "640 MiB", CpuText: "5.0 %", Processes: 2 }
              && Row(model, "Bastion") is { LifecycleText: "Background", PresenceText: "Background" },
            "Account row: name, game, lifecycle, visible/background, private RAM, commit, CPU and process count.");

        var accounts = model.AllAccounts.ToDictionary(row => row.ProfileId);
        var games = model.AllGames.ToDictionary(row => row.GameId);
        int resets = 0, adds = 0, removes = 0;
        void Count(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
            if (e.Action == NotifyCollectionChangedAction.Add) adds++;
            if (e.Action == NotifyCollectionChangedAction.Remove) removes++;
        }
        model.Accounts.CollectionChanged += Count;
        model.Games.CollectionChanged += Count;
        game.Accounts.CollectionChanged += Count;
        for (int i = 0; i < 5; i++) { lab.At += TimeSpan.FromSeconds(5); feed.Publish(lab.Sampler.Sample()); }
        Check(model.AllAccounts.All(row => ReferenceEquals(row, accounts[row.ProfileId])) && model.AllGames.All(row => ReferenceEquals(row, games[row.GameId]))
              && resets == 0 && adds == 0 && removes == 0,
            "Stable identity: five more samples update the same keyed rows in place; no list is reset, added to or rebuilt.");
    }

    private static void TestSortingAndMissingValues()
    {
        var (lab, directory, _) = Fleet();
        Guid d = lab.Account("acct-d", "game-2");
        lab.P(8, d, MonitoredProcessKind.Browser, 50 * MiB);
        lab.Counters.Remove(8);                                   // unreadable: RAM and commit unavailable
        directory.Accounts["acct-d"] = "Dune";
        var (model, _) = Measured(lab, directory);
        string Order() => string.Join(",", model.Accounts.Select(row => row.Name));
        Check(Row(model, "Dune") is { RamText: "—", CommitText: "—", Ram: null, Quality: ResourceQuality.Unavailable },
            "Missing values: an unreadable account shows a placeholder, never 0 MiB, and is Unavailable.");
        model.SortBy(ResourceSortKey.Ram, descending: true);
        Check(Order() == "Cinder,Aurora,Bastion,Dune", "Sort by private RAM, descending; the unavailable value sorts last.");
        model.SortBy(ResourceSortKey.Ram, descending: false);
        Check(Order() == "Bastion,Aurora,Cinder,Dune", "Sort by private RAM, ascending; the unavailable value still sorts last.");
        model.SortBy(ResourceSortKey.Cpu, descending: true);
        Check(Order() == "Cinder,Aurora,Bastion,Dune", "Sort by CPU, descending (10 %, 5 %, 0 %, unavailable).");
        model.SortBy(ResourceSortKey.Commit, descending: false);
        Check(Order() == "Bastion,Aurora,Cinder,Dune", "Sort by private commit, ascending.");
        model.SortBy(ResourceSortKey.Name, descending: false);
        Check(Order() == "Aurora,Bastion,Cinder,Dune" && model.SortText == "Sorted by name, ascending" && model.NameHeader == "Name ▲",
            "Sort by name, ascending, with the active column and direction shown.");
        model.SortBy(ResourceSortKey.Name);
        Check(Order() == "Dune,Cinder,Bastion,Aurora" && model.NameHeader == "Name ▼", "Choosing the active column again reverses the direction.");
        model.SortBy(ResourceSortKey.Ram);
        Check(model.SortDescending && model.RamHeader == "RAM ▼", "A new figure column starts largest first.");
        Check(string.Join(",", model.Games.Select(g => g.Name)) == "São Paulo Idle,Kingdom Clicker" && model.AllGames.Single(g => g.GameId == "game-2") is { RamText: "390 MiB", Quality: ResourceQuality.Partial },
            "Games sort by the same key (575 MiB before 390 MiB); a game with one unreadable account keeps its measured value as Partial.");

        // Deterministic tie-breaking: equal values at display precision fall back to the name, then the stable ID.
        var tie = new Lab();
        tie.P(1, null, MonitoredProcessKind.Host, 10 * MiB);
        var tieDirectory = new Directory();
        foreach (string name in new[] { "Zeta", "Alpha", "Mid" })
        {
            Guid environment = tie.Account(name, "g");
            tie.P(10 + tieDirectory.Accounts.Count, environment, MonitoredProcessKind.Browser, 100 * MiB + tieDirectory.Accounts.Count * 1000);
            tieDirectory.Accounts[name] = name;
        }
        var tieModel = new ResourceManagerModel(null, tieDirectory, () => tie.At);
        tieModel.Apply(tie.Sampler.Sample());
        tieModel.SortBy(ResourceSortKey.Ram, descending: true);
        Check(string.Join(",", tieModel.Accounts.Select(row => row.Name)) == "Alpha,Mid,Zeta",
            "Ties at display precision (sub-MiB differences) are broken by name, so rows do not reorder on jitter.");
    }

    private static void TestSearchSelectionAndExpansion()
    {
        var (lab, directory, _) = Fleet();
        var (model, feed) = Measured(lab, directory);
        model.SelectedAccount = Row(model, "Bastion");
        model.SearchText = "aur";
        Check(model.Accounts.Single().Name == "Aurora" && model.Games.Single().Accounts.Single().Name == "Aurora",
            "Search by account name filters both the flat and the grouped views.");
        Check(model.SelectedAccount?.Name == "Bastion", "A selection hidden by the filter is kept (by profile ID).");
        model.SearchText = "sao";
        Check(model.Accounts.Count == 2 && model.Games.Single().Name == "São Paulo Idle",
            "Search by game name shows that game's accounts; accents are ignored (sao matches São).");
        model.SearchText = "nothing-matches";
        Check(model.Accounts.Count == 0 && model.Games.Count == 0 && !model.HasResults
              && model.EmptyText == "No running game or account matches “nothing-matches”.",
            "An empty search result says so clearly.");
        model.SearchText = string.Empty;
        Check(model.Accounts.Count == 3 && model.SelectedAccount?.Name == "Bastion",
            "Clearing the search restores every row and the previous selection.");

        ResourceGameItem game = model.AllGames.Single(g => g.GameId == "game-1");
        game.IsExpanded = false;
        model.SortBy(ResourceSortKey.Cpu);
        lab.At += TimeSpan.FromSeconds(5);
        feed.Publish(lab.Sampler.Sample());
        Check(!game.IsExpanded && game.ExpandText == "Show accounts" && model.SelectedAccount?.Name == "Bastion",
            "Expansion and selection survive sorting and new samples.");

        // The game leaves (its accounts stop) and comes back: the collapsed preference is kept by game ID.
        List<ResourceSessionOwner> owners = [.. lab.Sessions];
        lab.Sessions.RemoveAll(owner => owner.GameId == "game-1");
        lab.At += TimeSpan.FromSeconds(5);
        feed.Publish(lab.Sampler.Sample());
        Check(model.AllGames.All(g => g.GameId != "game-1") && model.Accounts.All(row => row.Name != "Bastion"),
            "Stopped accounts and their game disappear from the lists (only active sessions are shown).");
        lab.Sessions.Clear();
        lab.Sessions.AddRange(owners);
        lab.At += TimeSpan.FromSeconds(5);
        feed.Publish(lab.Sampler.Sample());
        Check(!model.AllGames.Single(g => g.GameId == "game-1").IsExpanded && model.SelectedAccount?.Name == "Bastion",
            "A game that returns keeps its collapsed state, and the account returns to the selection.");
    }

    private static void TestPartialAndUnavailable()
    {
        var (lab, directory, env) = Fleet();
        var (model, feed) = Measured(lab, directory);
        // A renderer of Aurora becomes unreadable: RAM and commit partial for Aurora, its game and the app.
        lab.At += TimeSpan.FromSeconds(5);
        lab.Counters.Remove(3);
        feed.Publish(lab.Sampler.Sample());
        ResourceAccountItem aurora = Row(model, "Aurora");
        Check(aurora is { RamText: "100 MiB", Quality: ResourceQuality.Partial, QualityText: "Partial" }
              && aurora.QualityDetail.StartsWith("Private RAM: Partial · 1 of 2 processes measured", StringComparison.Ordinal)
              && aurora.QualityDetail.Contains("Private commit: Partial · 1 of 2 processes measured", StringComparison.Ordinal),
            "Partial RAM: the measured value is kept with explicit coverage (Partial · 1 of 2 processes measured).");
        Check(model.RamQuality == ResourceQuality.Partial && model.RamDetail == "Partial · 6 of 7 processes measured" && model.RamText == "895 MiB"
              && model.State == ResourceDisplayState.Partial && Row(model, "Cinder").Quality == ResourceQuality.Complete,
            "Partial RAM: the overview keeps its number with coverage; unrelated accounts stay Complete.");

        // A new process without a previous CPU reading makes CPU partial (never Live without qualification).
        var (lab2, directory2, env2) = Fleet();
        var (model2, feed2) = Measured(lab2, directory2);
        lab2.At += TimeSpan.FromSeconds(5);
        lab2.P(9, env2["c"], MonitoredProcessKind.Renderer, 10 * MiB, created: Seconds(lab2, -60));
        feed2.Publish(lab2.Sampler.Sample());
        Check(model2.CpuQuality == ResourceQuality.Partial && model2.CpuDetail == "Partial · 7 of 8 processes measured"
              && model2.State == ResourceDisplayState.Partial && Row(model2, "Cinder").Quality == ResourceQuality.Partial
              && Row(model2, "Aurora").Quality == ResourceQuality.Complete,
            "Partial CPU: a process without a previous counter is excluded and stated (7 of 8); the overview is Partial, not Live.");

        // Discovery failure: everything unavailable, no zeros.
        lab2.At += TimeSpan.FromSeconds(5);
        lab2.DiscoveryThrows = true;
        feed2.Publish(lab2.Sampler.Sample());
        lab2.DiscoveryThrows = false;
        Check(model2.State == ResourceDisplayState.Unavailable && model2.RamText == "—" && model2.CommitText == "—" && model2.CpuText == "—"
              && model2.TotalRamText == "Unavailable" && model2.Pressure == ResourcePressureState.Unknown,
            "A failed sample shows Unavailable placeholders, never 0 MiB or 0 %, and claims no pressure level.");
    }

    private static void TestFreshness()
    {
        var (lab, directory, _) = Fleet();
        DateTimeOffset now = lab.At;
        var feed = new Feed();
        var model = new ResourceManagerModel(feed, directory, () => now);
        model.Attach();
        feed.Publish(lab.Sampler.Sample());
        Check(model.FreshnessText == "Updated just now" && !model.IsStale, "Freshness: a new sample is current.");
        now = lab.At.AddSeconds(9);
        feed.Tick();
        Check(model.FreshnessText == "Updated 9 s ago" && !model.IsStale && model.State == ResourceDisplayState.Live,
            "Freshness: the monitor's own tick updates the age without a timer of its own.");
        now = lab.At.AddSeconds(20);
        feed.Tick();
        Check(model.IsStale && model.State == ResourceDisplayState.Stale && model.StatusText == "Out of date" && model.FreshnessText == "Last measured 20 s ago",
            "Stale: no new sample for more than 16 s is labelled out of date; the figures are kept but not presented as current.");
        now = lab.At.AddSeconds(-30);
        feed.Tick();
        Check(model.IsStale && model.State == ResourceDisplayState.Stale && model.FreshnessText.StartsWith("The measurement time is ahead", StringComparison.Ordinal),
            "Future timestamp: a measurement time ahead of the clock is never treated as current.");
        now = lab.At.AddSeconds(1);
        feed.Tick();
        Check(!model.IsStale && model.State == ResourceDisplayState.Live, "Freshness recovers when the clock and the sample agree again.");
    }

    private static void TestSystemMemoryAndPressure()
    {
        var (lab, directory, _) = Fleet();
        var model = new ResourceManagerModel(null, directory, () => lab.At);
        model.Apply(lab.Sampler.Sample());
        Check(model is { TotalRamText: "16.00 GiB", AvailableRamText: "6.00 GiB", UsedRamText: "10.00 GiB", SystemCommitText: "20.00 GiB",
                  CommitLimitText: "40.00 GiB", Pressure: ResourcePressureState.Normal, PressureText: "Normal" } && Math.Abs(model.UsedRamFraction - 0.625) < 1e-9,
            "System memory: installed, available and used RAM, system commit and commit limit are shown separately from DRIFTR's figures.");
        lab.System = null;
        model.Apply(lab.Sampler.Sample());
        Check(model is { Pressure: ResourcePressureState.Unknown, PressureText: "Unknown", TotalRamText: "Unavailable", HasUsedRamBar: false }
              && model.PressureDetail.StartsWith("Windows memory information is unavailable", StringComparison.Ordinal),
            "Unknown pressure: without Windows telemetry the pressure is Unknown, never Normal.");
        lab.System = new SystemMemoryInfo(16L << 30, 6L << 30, 20L << 30, 40L << 30, 0, false, PhysicalAvailable: false);
        model.Apply(lab.Sampler.Sample());
        Check(model is { Pressure: ResourcePressureState.Unknown, TotalRamText: "Unavailable", SystemCommitText: "20.00 GiB" },
            "Partly unavailable telemetry: no pressure claim; the commit figures that were read are still shown.");
        lab.System = new SystemMemoryInfo(16L << 30, 1L << 30, 38L << 30, 40L << 30, 94, true);
        model.Apply(lab.Sampler.Sample());
        Check(model is { Pressure: ResourcePressureState.High, PressureText: "High" }, "High pressure is shown with its own label.");
    }

    private static void TestFaultedAccountIsolation()
    {
        var (lab, directory, env) = Fleet();
        Guid d = lab.Env();
        lab.Owner("acct-d", "game-2", d, SessionState.Faulted, SessionPresence.Background);
        directory.Accounts["acct-d"] = "Dune";
        var (model, _) = Measured(lab, directory);
        ResourceAccountItem dune = Row(model, "Dune");
        Check(dune is { IsRunning: false, LifecycleText: "Failed · browser stopped", PresenceText: "", Quality: ResourceQuality.Complete, Processes: 0 }
              && dune.QualityDetail == "Its browser environment was read and has no processes now.",
            "Faulted account: its lifecycle is shown separately from measurement quality (a successfully read, empty environment).");
        Check(model.AllAccounts.Where(row => row.Name != "Dune").All(row => row.Quality == ResourceQuality.Complete)
              && model.AllGames.All(game => game.Quality == ResourceQuality.Complete),
            "Faulted account: it never makes unrelated healthy accounts or games Partial.");
        ResourceGameItem kingdom = model.AllGames.Single(game => game.GameId == "game-2");
        Check(kingdom.Running == 1 && kingdom.SessionsText == "1 running · 1 visible · 0 background · 1 not running" && model.Running == 3,
            "Faulted account: running-only counts exclude it, and the game row says one account is not running.");
    }

    private static void TestDiagnostics()
    {
        var lab = new Lab();
        lab.P(1, null, MonitoredProcessKind.Host, 150 * MiB);
        Guid a = lab.Account("a", "g");
        lab.P(2, a, MonitoredProcessKind.Browser, 220 * MiB);
        Guid b = lab.Account("b", "g");
        lab.P(3, b, MonitoredProcessKind.Browser, 175 * MiB);
        lab.Processes.Add(new(4, MonitoredProcessKind.Gpu, null, a));
        lab.Processes.Add(new(4, MonitoredProcessKind.Gpu, null, b));    // claimed by two environments: shared
        lab.Counter(4, 90 * MiB, lab.FileTime - 60 * TimeSpan.TicksPerSecond);
        Guid orphan = lab.Env();
        lab.P(5, orphan, MonitoredProcessKind.Utility, 25 * MiB);        // no owner: unattributed
        var directory = new Directory();
        directory.Accounts["a"] = "A";
        directory.Accounts["b"] = "B";
        var model = new ResourceManagerModel(null, directory, () => lab.At);
        model.Apply(lab.Sampler.Sample());
        ResourceBreakdownItem Line(string key) => model.Breakdown.Single(row => row.Key == key);
        Check(Line("host").RamText == "150 MiB" && Line("shared").RamText == "90 MiB" && Line("unattributed").RamText == "25 MiB"
              && Line("browser").RamText == "510 MiB" && model.RamText == "660 MiB",
            "Diagnostics: host, browser subtotal, shared and unattributed usage reconcile with the measured total (150 + 510 = 660 MiB).");
        Check(Row(model, "A").RamText == "220 MiB" && Row(model, "B").RamText == "175 MiB",
            "Shared and unattributed memory is never divided among accounts.");
        Check(model.MeasuredProcessesText == "5 measured DRIFTR processes, each counted once" && model.RamCoverageText == "All 5 processes measured"
              && model.DiscoveryText.StartsWith("3 of 3 enumerated", StringComparison.Ordinal) && model.CpuCoverageText == "Needs a second sample",
            "Diagnostics: measured process count, per-metric coverage and browser environment discovery.");
        Check(model.CensusStatusText == "No census has run yet." && model.CensusRows.Count == 0,
            "Diagnostics: without a process-tree reader the census is reported as not run, with no rows.");
    }

    private static void TestCensusPresentation()
    {
        var (lab, directory, _) = Fleet();
        var (model, feed) = Measured(lab, directory);
        Check(model.CensusFreshness == CensusFreshness.Cached && model.CensusStatusText == "From the census 5 s ago; browser environments are unchanged since."
              && model.CensusCountsText.StartsWith("6 processes reported by WebView2 (6 found in DRIFTR's process tree) · 3 additional helper processes", StringComparison.Ordinal),
            "Census: its freshness is separate from the sample's; a cached census states its age, never 'measured now'.");
        Check(model.CensusUsageText == "Additional helpers: private RAM 6.0 MiB · private commit 12 MiB · CPU needs a second census"
              && model.CensusRows.Count == 3 && model.RamText == "1.09 GiB",
            "Census: complementary processes are measured separately and are not added to the application totals.");
        for (int i = 0; i < 5; i++) { lab.At += TimeSpan.FromSeconds(5); feed.Publish(lab.Sampler.Sample()); }
        Check(model.CensusFreshness == CensusFreshness.Measured && model.CensusStatusText == "Measured with this sample."
              && model.CensusUsageText.EndsWith("(average over 30 s)", StringComparison.Ordinal),
            "Census: a fresh census says so, with its 30 s CPU window.");
    }

    private static void TestIncidents()
    {
        var (lab, directory, env) = Fleet();
        Guid auroraSession = lab.Sessions.Single(owner => owner.ProfileId == "acct-a").SessionId;
        lab.Journal.Record(DateTimeOffset.UtcNow.AddDays(-2), "acct-c", Guid.NewGuid(), Guid.NewGuid(), CoreWebView2ProcessFailedKind.GpuProcessExited);
        lab.Journal.Record(DateTimeOffset.UtcNow, "acct-a", auroraSession, env["a"], CoreWebView2ProcessFailedKind.RenderProcessUnresponsive);
        var (model, feed) = Measured(lab, directory);
        Check(model.Incidents.Count == 2 && model.Incidents[0] is { IsCurrent: true, StateText: "Current", AccountText: "Aurora" }
              && model.Incidents[1] is { IsCurrent: false, StateText: "Earlier session", AccountText: "Cinder" },
            "Incidents: current incidents of active generations and earlier ones are listed newest first and labelled.");
        BrowserProcessFailure old = lab.Journal.Snapshot()[0];
        Check(model.Incidents[1].TimeText == ResourceSummary.IncidentTime(old.At, UiText.Instance.Culture) && model.Incidents[1].TimeText.Contains('/'),
            "Incidents: an earlier day's incident carries its date, so it never looks like today's.");
        Check(Row(model, "Aurora").HasIncident && !Row(model, "Cinder").HasIncident && model.IncidentSummary == "1 current process incident"
              && model.AllGames.Single(game => game.GameId == "game-1").Incidents == 1,
            "Incidents: only the current one marks its account and game; history never marks a healthy account.");
        Check(model.Incidents.Select(item => item.Key).SequenceEqual(["#2", "#1"]), "Incidents are keyed by their unique sequence.");
        DateTimeOffset recovered = DateTimeOffset.UtcNow;
        lab.Journal.RecordRendererRecovery(recovered, auroraSession, env["a"]);
        lab.At += TimeSpan.FromSeconds(5);
        feed.Publish(lab.Sampler.Sample());
        Check(model.Incidents[0] is { IsCurrent: false, Key: "#2" } &&
              model.Incidents[0].StateText.StartsWith("Recovered", StringComparison.Ordinal) &&
              !Row(model, "Aurora").HasIncident && model.IncidentSummary.Length == 0,
            "Confirmed navigation recovery keeps the incident and clears active account and game warnings.");
        lab.Journal.Record(recovered, "acct-a", auroraSession, env["a"], CoreWebView2ProcessFailedKind.GpuProcessExited);
        lab.At += TimeSpan.FromSeconds(5);
        feed.Publish(lab.Sampler.Sample());
        Check(model.Incidents[0] is { IsCurrent: false, StateText: "Recorded", Key: "#3" },
            "A diagnostic event remains visible without marking the account failed.");
    }

    private static void TestTrendHistory()
    {
        var (lab, directory, _) = Fleet();
        var feed = new Feed();
        var model = new ResourceManagerModel(feed, directory, () => lab.At);
        model.Attach();
        for (int i = 0; i < 40; i++)
        {
            if (i == 30) lab.DiscoveryThrows = true;
            feed.Publish(lab.Sampler.Sample());
            lab.DiscoveryThrows = false;
            lab.At += TimeSpan.FromSeconds(5);
        }
        Check(feed.History.Count == 24 && model.RamTrend.Count == 24 && model.CpuTrend.Count == 24,
            "Trends use only the monitor's bounded history (24 samples); 40 published samples never grow the charts.");
        Check(model.RamTrend.Count(point => point.Value is null) == 1 && model.RamTrend.All(point => point.Value is null or > 0)
              && model.CpuTrend.First(point => point.Value is null).SecondsAgo == model.RamTrend.First(point => point.Value is null).SecondsAgo,
            "Trends: a failed sample is a gap (null), never a zero-valued point.");
        Check(model.RamTrend.Max(point => point.SecondsAgo) <= ResourceManagerModel.TrendWindow.TotalSeconds && model.RamTrendMaximum == 2048
              && model.RamTrendScaleText == "2 GiB"
              && model.RamTrendText.StartsWith("Private RAM trend: 1.09 GiB to 1.09 GiB over 23 samples, 1 gaps.", StringComparison.Ordinal),
            "Trends: two minutes wide, with a stable axis and an accessible summary that counts gaps.");
        lab.Counters.Remove(3);
        feed.Publish(lab.Sampler.Sample());
        Check(model.RamTrend[^1] is { Partial: true, Value: > 0 }, "Trends: a partial measurement is marked as partial.");
        Check(ResourceManagerModel.NiceCeiling(0.7) == 1 && ResourceManagerModel.NiceCeiling(1234) == 2000 && ResourceManagerModel.NiceCeiling(45) == 50,
            "Trend axes round up to 1, 2 or 5 × 10ⁿ.");
    }

    // ------------------------------------------------------------------ lifecycle and subscriptions

    private static void TestSubscriptions()
    {
        var (lab, directory, _) = Fleet();
        var feed = new Feed();
        FieldInfo languageField = typeof(UiText).GetField("LanguageChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
        int Language() => (languageField.GetValue(UiText.Instance) as Delegate)?.GetInvocationList().Length ?? 0;
        int languageBefore = Language();
        var model = new ResourceManagerModel(feed, directory, () => lab.At);
        Check(feed.SampledHandlers == 0 && feed.TickedHandlers == 0, "A model that is not attached holds no subscription.");
        model.Attach();
        model.Attach();
        Check(feed.SampledHandlers == 1 && feed.TickedHandlers == 1 && Language() == languageBefore + 1 && model.IsAttached,
            "Attaching twice creates one Sampled and one Ticked subscription (no duplicates).");
        feed.Publish(lab.Sampler.Sample());
        model.Detach();
        model.Detach();
        Check(feed.SampledHandlers == 0 && feed.TickedHandlers == 0 && Language() == languageBefore && !model.IsAttached,
            "Detaching (also twice) removes every subscription.");
        lab.At += TimeSpan.FromSeconds(5);
        string before = model.RamText;
        lab.Counters[3] = lab.Counters[3] with { PrivateWorkingSetBytes = 900 * MiB };
        feed.Publish(lab.Sampler.Sample());
        Check(model.RamText == before, "A detached model receives nothing (the monitor keeps sampling for its other consumers).");
        for (int cycle = 0; cycle < 10; cycle++)
        {
            var window = new ResourceManagerModel(feed, directory, () => lab.At);
            window.Attach();
            window.Dispose();
        }
        Check(feed.SampledHandlers == 0 && feed.TickedHandlers == 0 && Language() == languageBefore,
            "Ten open/close cycles leave no subscription behind.");
        model.Attach();
        Check(model.RamText != before && feed.SampledHandlers == 1, "Reattaching shows the latest snapshot at once and subscribes once.");
        model.Dispose();
    }

    private static async Task TestThrowingSubscriberAsync()
    {
        var (lab, directory, _) = Fleet(census: false);
        using var monitor = new ResourceMonitor(lab.Sampler, Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(5), 24);
        monitor.Sampled += (_, _) => throw new InvalidOperationException("synthetic");
        var model = new ResourceManagerModel(monitor, directory, () => lab.At);
        model.Attach();
        monitor.Sampled += (_, _) => throw new FormatException("synthetic");
        await monitor.SampleAsync();
        lab.At += TimeSpan.FromSeconds(5);
        await monitor.SampleAsync();
        Check(model.Accounts.Count == 3 && model.CpuText != "—" && monitor.History.Count == 2,
            "A throwing subscriber before and after the Resource Manager does not stop its updates or sampling.");
        Check(model.Faults.Count == 2 && model.Faults.All(fault => fault.Text.StartsWith("Snapshot subscriber: ", StringComparison.Ordinal))
              && model.Faults.All(fault => !fault.Text.Contains("synthetic", StringComparison.Ordinal) && !fault.Detail.Contains("synthetic", StringComparison.Ordinal)),
            "Contained monitoring faults are listed by type and count only, never with exception messages.");
        Check(monitor.SubscriberCounts == (3, 1), "The Resource Manager adds exactly one Sampled and one Ticked handler to the monitor.");
        model.Detach();
        Check(monitor.SubscriberCounts == (2, 0) && !monitor.IsSampling, "Closing it removes only its own handlers; monitoring continues.");
        Check(await monitor.SampleAsync() is not null, "Monitoring keeps sampling after the Resource Manager closes.");
    }

    private static void TestPoliciesInert()
    {
        Type type = typeof(ResourceManagerModel);
        string[] forbidden = ["Mode", "Policy", "Budget", "Target", "Suspend", "Trim", "Reload", "Terminate", "Optimiz"];
        var writable = type.GetProperties(BindingFlags.Instance | BindingFlags.Public).Where(property => property.SetMethod?.IsPublic == true)
            .Select(property => property.Name).ToArray();
        var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly).Select(method => method.Name).ToArray();
        Check(writable.SequenceEqual(["SearchText", "SelectedAccount"]) && !methods.Any(name => forbidden.Any(word => name.Contains(word, StringComparison.Ordinal)))
              && !new ResourceManagerModel(null, new Directory()).PoliciesActive,
            "Inactive policies: the model's only writable state is search and selection; no member selects, stores or applies a mode, budget or memory target.");
        Check(UiText.Get("rm.modes.inactive", UiLanguage.English).StartsWith("Not active. No resource policy is optimizing memory.", StringComparison.Ordinal)
              && !UiText.Get("rm.unlimited.body", UiLanguage.English).Contains("full speed", StringComparison.Ordinal),
            "Inactive policies are labelled as such, and no text claims browsers run at full speed in the background.");
    }

    private static void TestSixteenAccountsAndLargeLibrary()
    {
        var lab = new Lab();
        lab.P(1, null, MonitoredProcessKind.Host, 150 * MiB);
        var directory = new Directory { SessionLimit = 16, SavedAccounts = 500 };
        int pid = 10;
        for (int i = 0; i < 16; i++)
        {
            string game = $"game-{i % 4}";
            Guid environment = lab.Account($"acct-{i:00}", game, presence: i < 4 ? SessionPresence.Visible : SessionPresence.Background);
            lab.P(pid++, environment, MonitoredProcessKind.Browser, (60 + i) * MiB);
            lab.P(pid++, environment, MonitoredProcessKind.Renderer, (200 + 10 * i) * MiB);
            directory.Accounts[$"acct-{i:00}"] = $"Synthetic account {i + 1:00} with a deliberately long display name";
            directory.Games[game] = new($"Synthetic game {i % 4 + 1}", $"G{i % 4 + 1}", i % 4);
        }
        var model = new ResourceManagerModel(null, directory, () => lab.At);
        model.Apply(lab.Sampler.Sample());
        Check(model.Accounts.Count == 16 && model.AllAccounts.Count == 16 && model.Games.Count == 4 && model.Games.All(game => game.Accounts.Count == 4)
              && model.Running == 16 && model.Visible == 4 && model.Background == 12 && model.CapacityText == "16 of 16",
            "Sixteen synthetic accounts: 16 rows in 4 games with 4 visible and 12 background.");
        Check(model.NotRunningText == "484 saved accounts are not running and use no browser." && model.AllAccounts.Count == 16,
            "A 500-account library instantiates rows only for the 16 active sessions; the rest are summarised.");
    }

    private static void TestLocalization()
    {
        var (lab, directory, _) = Fleet();
        var (model, _) = Measured(lab, directory);
        UiText.Instance.Language = UiLanguage.Portuguese;
        try
        {
            Check(model.StatusText == "Ao vivo" && model.CapacityText == "3 de 4" && model.RamText == "1,09 GiB" && model.CpuText == "15,0 %"
                  && Row(model, "Bastion").LifecycleText == "Segundo plano" && model.SortText == "Ordenado por RAM privada, decrescente"
                  && model.PressureText == "Normal" && model.TotalRamText == "16,00 GiB",
                "Brazilian Portuguese: every text and number format follows the language at once (decimal comma).");
            Check(model.CensusStatusText.StartsWith("Do censo de 5 s atrás", StringComparison.Ordinal) && Row(model, "Aurora").QualityText == "Completa",
                "Brazilian Portuguese: census and quality labels are translated.");
        }
        finally
        {
            UiText.Instance.Language = UiLanguage.English;
        }
        Check(model.StatusText == "Live" && model.RamText == "1.09 GiB", "Switching back to English relocalizes again.");
        Check(ResourceManagerModel.BinaryBytes(123L << 30, UiText.Instance.Culture) == "123.00 GiB"
              && ResourceManagerModel.BinaryBytes(2048L << 30, UiText.Instance.Culture) == "2048.00 GiB"
              && ResourceManagerModel.BinaryBytes(5 * MiB + MiB / 2, UiText.Instance.Culture) == "5.5 MiB",
            "Large and small memory values use binary units without overflow.");
        var placeholder = new System.Text.RegularExpressions.Regex(@"\{(\d+)[^}]*\}");
        foreach (string key in UiText.Keys.Where(key => key.StartsWith("rm.", StringComparison.Ordinal)))
        {
            string en = UiText.Get(key, UiLanguage.English), pt = UiText.Get(key, UiLanguage.Portuguese);
            if (en.Length == 0 || pt.Length == 0 || !placeholder.Matches(en).Select(m => m.Value).Order().SequenceEqual(placeholder.Matches(pt).Select(m => m.Value).Order()))
                throw new InvalidOperationException($"Resource Manager text {key} is incomplete or its placeholders differ.");
        }
        Check(true, "Every Resource Manager text exists in English and Portuguese with the same placeholders.");
    }

    // ------------------------------------------------------------------ the real window (off-screen, own STA thread)

    private static void TestWindow()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { WindowChecks(); }
            catch (Exception exception) { failure = exception; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("Resource Manager window test failed: " + failure.Message, failure);
    }

    private static void EnsureApplication()
    {
        if (Application.Current is not null) return;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/DRIFTR;component/Themes/Tokens.xaml") });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/DRIFTR;component/Themes/Controls.xaml") });
        app.Resources["DriftrWindowIcon"] = BitmapFrame.Create(new Uri("pack://application:,,,/DRIFTR;component/Assets/driftr.ico"));
    }

    private static void WindowChecks()
    {
        EnsureApplication();
        var (lab, directory, _) = Fleet();
        var feed = new Feed();
        var model = new ResourceManagerModel(feed, directory, () => lab.At);
        var window = new ResourceManagerWindow(model)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false
        };
        Check(model.IsAttached && feed.SampledHandlers == 1, "Window: constructing the Resource Manager attaches its model once.");
        window.Show();
        feed.Publish(lab.Sampler.Sample());
        lab.At += TimeSpan.FromSeconds(5);
        feed.Publish(lab.Sampler.Sample());
        Check(window.HasResourceControls, "Window: all three resource mode choices are displayed.");
        foreach (string section in new[] { "Overview", "Games", "Accounts", "Diagnostics", "Modes" })
        {
            window.ShowSection(section);
            foreach ((double width, double height) in new[] { (1000.0, 700.0), (1280.0, 720.0), (680.0, 480.0) })
            {
                window.Width = width;
                window.Height = height;
                window.UpdateLayout();
            }
        }
        Check(window.CurrentSection == "Modes" && window.ActualWidth > 0, "Window: every section lays out at 1000×700, 1280×720 and the 680×480 minimum.");
        var sortStatus = (TextBlock)window.FindName("SortStatus");
        var sortShown = new List<string>();
        foreach (string section in new[] { "Overview", "Games", "Accounts", "Diagnostics", "Modes" })
        {
            window.ShowSection(section);
            if (sortStatus.Visibility == Visibility.Visible) sortShown.Add(section);
        }
        Check(string.Join(",", sortShown) == "Games,Accounts",
            "Window: the sort status is shown only with the two sortable lists, never on Overview, Diagnostics or Optimization.");
        window.ShowSection("Overview");
        window.UpdateLayout();
        var partialAmber = System.Windows.Media.Color.FromRgb(0xE9, 0xB4, 0x4C);
        var seriesColours = Visuals(window).OfType<PokeQuad.Controls.TrendChart>()
            .Select(chart => (chart.Stroke as System.Windows.Media.SolidColorBrush)?.Color).ToArray();
        Check(seriesColours.Length == 2 && seriesColours.All(colour => colour is not null && colour != partialAmber) && seriesColours.Distinct().Count() == 2,
            "Window: neither trend series uses the amber reserved for partial points, so the legend's 'amber dots are partial' holds on both charts.");
        var list = (ListBox)window.FindName("AccountList");
        window.ShowSection("Accounts");
        window.UpdateLayout();
        Check(VirtualizingPanel.GetIsVirtualizing(list) && VirtualizingPanel.GetVirtualizationMode(list) == VirtualizationMode.Recycling && list.Items.Count == 3,
            "Window: the flat account list is virtualized (recycling) and bound to the model's rows.");
        model.SelectedAccount = Row(model, "Cinder");
        window.UpdateLayout();
        Check(ReferenceEquals(list.SelectedItem, Row(model, "Cinder")), "Window: the list follows the model's selection.");
        window.Close();
        Check(!model.IsAttached && feed.SampledHandlers == 0 && feed.TickedHandlers == 0, "Window: closing it detaches every subscription.");
        ResponsiveAndAccessibilityChecks();
        ShadowWindowChecks();
    }

    /// <summary>
    /// Phase 5E.1: a policy service driven through a synthetic monitor feed (no browser), shown in the real window. The
    /// Balanced lane sees 88 % physical load from <paramref name="pressureFrom"/> seconds on (injected readings only).
    /// </summary>
    private static (ResourceManagerModel Model, PokeQuad.Resources.Policy.ResourcePolicyService Service, ResourcePolicyTests.FakeFeed Feed)
        ShadowFixture(int seconds, int? pressureFrom = null)
    {
        var (lab, feed, _, clock, service) = ResourcePolicyTests.ServiceFixture();
        var names = new Directory();
        names.Accounts["acct-a"] = "Cinder";
        names.Games["game-1"] = new("Synthetic game", "SG", 3);
        service.Start();
        for (int second = 0; second <= seconds; second += 5)
        {
            if (pressureFrom is int from && second >= from)
                lab.System = new SystemMemoryInfo(16L << 30, 2L << 30, 20L << 30, 40L << 30, 88, false);
            clock.Now = TimeSpan.FromSeconds(second);
            lab.At = ResourceHardeningTests.Epoch + TimeSpan.FromSeconds(second);
            feed.Tick();
            feed.Publish(lab.Sampler.Sample());
        }
        return (new ResourceManagerModel(feed, names, () => lab.At, policy: service), service, feed);
    }

    private static void ShadowWindowChecks()
    {
        var (model, service, feed) = ShadowFixture(seconds: 180, pressureFrom: 0);
        var window = new ResourceManagerWindow(model)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false
        };
        Check(service.ChangedSubscribers == 2 && model.Shadow.IsAttached, "Shadow window: opening the Resource Manager subscribes its shadow diagnostics and control summary once each.");
        window.Show();
        window.ShowSection("Modes");
        foreach ((double width, double height) in new[] { (1000.0, 700.0), (1280.0, 720.0), (680.0, 480.0), (1920.0, 1080.0) })
        {
            window.Width = width;
            window.Height = height;
            window.UpdateLayout();
        }
        Check(window.HasResourceControls && service.ActualView is null,
            "Shadow window: the optimization area displays the three mode choices and no actual policy is armed.");
        FrameworkElement? card = Visuals(window).OfType<FrameworkElement>()
            .FirstOrDefault(element => System.Windows.Automation.AutomationProperties.GetAutomationId(element) == "ShadowPolicy");
        Check(card is not null && card.ActualWidth > 0 && card.ActualHeight > 0, "Shadow window: the simulation card lays out at every size, down to the 680×480 minimum.");
        Check(model.Shadow.Lanes.Count == 3 && model.Shadow.Lanes[0].IsConfigured && model.Shadow.Sessions.Count == 1 &&
              model.Shadow.Sessions[0].BalancedLow && model.Shadow.Sessions[0].ConservativeLow,
            "Shadow window: under injected sustained pressure both simulated lanes would hold the background session at Low; Performance (configured) would not.");
        Check(service.Lanes.All(lane => lane.Engine.View().Counters.Applied == 0) && service.Lanes.All(lane => lane.Engine.Execution == PokeQuad.Resources.Policy.PolicyExecution.Shadow),
            "Shadow window: nothing was applied; every lane is shadow-only.");
        window.Close();
        Check(service.ChangedSubscribers == 0 && !model.Shadow.IsAttached && feed.Handlers == (1, 1),
            "Shadow window: closing removes the window's subscriptions; the service keeps its single feed subscription for the rest of the run.");
        for (int cycle = 0; cycle < 5; cycle++)
        {
            var again = new ResourceManagerWindow(new ResourceManagerModel(feed, new Directory(), policy: service))
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false
            };
            again.Show();
            again.Close();
        }
        Check(service.ChangedSubscribers == 0 && feed.Handlers == (1, 1), "Shadow window: five open/close cycles leave no duplicate subscription.");
        service.Dispose();
        Check(feed.Handlers == (0, 0), "Shadow window: disposing the service removes its feed subscription.");
    }

    private static IEnumerable<DependencyObject> Visuals(DependencyObject root)
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (DependencyObject descendant in Visuals(child)) yield return descendant;
        }
    }

    /// <summary>
    /// Sixteen synthetic rows with long names and large values: every section at the required sizes and their 125 % / 150 %
    /// equivalents (window sizes in device-independent pixels; no mixed-DPI hardware is involved), keyboard tab stops, focus
    /// visuals, screen-reader names, truncation with tooltips and scrolling.
    /// </summary>
    private static void ResponsiveAndAccessibilityChecks()
    {
        var lab = new Lab(census: false, system: true);
        lab.System = new SystemMemoryInfo(256L << 30, 100L << 30, 300L << 30, 512L << 30, 61, false);
        lab.P(1, null, MonitoredProcessKind.Host, 150 * MiB);
        var directory = new Directory { SessionLimit = 16, SavedAccounts = 40 };
        int pid = 10;
        for (int i = 0; i < 16; i++)
        {
            string game = $"game-{i % 4}";
            Guid environment = lab.Account($"acct-{i:00}", game, presence: i < 4 ? SessionPresence.Visible : SessionPresence.Background);
            lab.P(pid++, environment, MonitoredProcessKind.Browser, i == 0 ? 123L << 30 : (60 + i) * MiB);
            lab.P(pid++, environment, MonitoredProcessKind.Renderer, (200 + 10 * i) * MiB);
            directory.Accounts[$"acct-{i:00}"] = $"Synthetic account {i + 1:00} with a deliberately long display name that cannot fit";
            directory.Games[game] = new($"Synthetic game {i % 4 + 1} with an unusually long title for truncation", $"G{i % 4 + 1}", i % 4);
        }
        var feed = new Feed();
        var model = new ResourceManagerModel(feed, directory, () => lab.At);
        var window = new ResourceManagerWindow(model)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false
        };
        window.Show();
        feed.Publish(lab.Sampler.Sample());
        lab.At += TimeSpan.FromSeconds(5);
        feed.Publish(lab.Sampler.Sample());
        Check(Row(model, "Synthetic account 01 with a deliberately long display name that cannot fit").RamText == "123.20 GiB",
            "Responsive: a large value (123 GiB) is formatted in binary units.");

        // 1280×720, 1600×900, 1920×1080, the 680×480 minimum, and the DIP sizes of 1280×720 and 1920×1080 at 125 % and 150 %.
        (double W, double H, string Label)[] sizes =
        [
            (1280, 720, "1280×720"), (1600, 900, "1600×900"), (1920, 1080, "1920×1080"), (680, 480, "680×480 minimum"),
            (1024, 576, "1280×720 at 125 %"), (853, 480, "1280×720 at 150 %"), (1536, 864, "1920×1080 at 125 %")
        ];
        var problems = new List<string>();
        foreach (var language in new[] { UiLanguage.English, UiLanguage.Portuguese })
        {
            UiText.Instance.Language = language;
            foreach (var (w, h, label) in sizes)
            {
                window.Width = w;
                window.Height = h;
                foreach (string section in new[] { "Overview", "Games", "Accounts", "Diagnostics", "Modes" })
                {
                    window.ShowSection(section);
                    window.UpdateLayout();
                    var root = (FrameworkElement)window.Content;
                    var close = (FrameworkElement)window.FindName("ResourceManagerCloseButton") ?? Visuals(window).OfType<Button>().First(b => AutomationProperties.GetAutomationId(b) == "ResourceManagerClose");
                    Point corner = close.TranslatePoint(new Point(close.ActualWidth, close.ActualHeight), root);
                    if (corner.X > root.ActualWidth + 0.5 || corner.Y > root.ActualHeight + 0.5) problems.Add($"{language} {label} {section}: Close is outside the window");
                    foreach (ScrollViewer viewer in Visuals(window).OfType<ScrollViewer>().Where(v => v.IsVisible))
                        if (viewer.ExtentWidth > viewer.ViewportWidth + 1) problems.Add($"{language} {label} {section}: horizontal overflow {viewer.ExtentWidth:0} > {viewer.ViewportWidth:0}");
                }
            }
        }
        UiText.Instance.Language = UiLanguage.English;
        Check(problems.Count == 0, $"Responsive: every section fits without horizontal overflow at 7 sizes in English and Portuguese ({string.Join("; ", problems.Take(4))}).");

        window.Width = 680;
        window.Height = 480;
        window.ShowSection("Accounts");
        window.UpdateLayout();
        var list = (ListBox)window.FindName("AccountList");
        ScrollViewer listScroll = Visuals(list).OfType<ScrollViewer>().First();
        Check(list.Items.Count == 16 && listScroll.ScrollableHeight > 0 && listScroll.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled,
            "Responsive: sixteen rows scroll vertically in the compact window.");
        TextBlock[] names = Visuals(list).OfType<TextBlock>().Where(t => t.Text.StartsWith("Synthetic account", StringComparison.Ordinal)).ToArray();
        Check(names.Length > 0 && names.All(t => t.TextTrimming != TextTrimming.None && t.ToolTip is not null),
            "Responsive: long account names are trimmed with an ellipsis and keep the full name in a tooltip.");

        // Keyboard and screen reader: every visible interactive element is a focusable tab stop with a focus visual and a name.
        var unnamed = new List<string>();
        int interactive = 0;
        foreach (string section in new[] { "Overview", "Games", "Accounts", "Diagnostics", "Modes" })
        {
            window.Width = 1280;
            window.Height = 720;
            window.ShowSection(section);
            window.UpdateLayout();
            // Scroll bar parts (RepeatButton, Thumb) are not tab stops in WPF by design and are excluded.
            var scrollBarParts = Visuals(window).OfType<System.Windows.Controls.Primitives.ScrollBar>().SelectMany(Visuals).ToHashSet();
            foreach (Control control in Visuals(window).OfType<Control>().Where(c => c.IsVisible && !scrollBarParts.Contains(c)
                         && c is System.Windows.Controls.Primitives.ButtonBase or TextBox or ListBoxItem))
            {
                interactive++;
                var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(control);
                string name = peer?.GetName() ?? "";
                // A focus visual, or (text boxes) the theme's focus border on IsKeyboardFocused.
                bool focusVisual = control.FocusVisualStyle is not null || control.Template?.Triggers.OfType<Trigger>()
                    .Any(trigger => trigger.Property == UIElement.IsKeyboardFocusedProperty) == true;
                if (name.Length == 0 || name.StartsWith("PokeQuad.", StringComparison.Ordinal) || !control.Focusable || !KeyboardNavigation.GetIsTabStop(control) || !focusVisual)
                    unnamed.Add($"{section}:{control.GetType().Name}:{AutomationProperties.GetAutomationId(control)}:{name}:{(focusVisual ? "" : "no-focus-visual")}");
            }
        }
        Check(interactive > 40 && unnamed.Count == 0,
            $"Keyboard and screen reader: all {interactive} visible buttons, toggles, rows and the search box are tab stops with a focus visual and an accessible name ({string.Join("; ", unnamed.Take(5))}).");
        var account = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        string rowName = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(account)!.GetName();
        Check(rowName.Contains("Synthetic account", StringComparison.Ordinal) && rowName.Contains("GiB", StringComparison.Ordinal),
            $"Screen reader: an account row reads its name and values ({rowName}).");
        window.Close();
        model.Dispose();
    }

    // ------------------------------------------------------------------ labelled fixture screenshots (owner review)

    /// <summary>
    /// <c>DRIFTR.Tests --resource-fixture-shots &lt;dir&gt;</c>: renders the real Resource Manager window bound to synthetic
    /// snapshots (the Lab fixture: no browser, profile, game or network) with <see cref="RenderTargetBitmap"/>, i.e. the
    /// window's own visual tree, never screen pixels. Every image carries a "SYNTHETIC FIXTURE" band so it cannot be
    /// mistaken for live data.
    /// </summary>
    internal static int FixtureShots(string directory, bool controlsOnly = false)
    {
        System.IO.Directory.CreateDirectory(directory);
        Exception? failure = null;
        var written = new List<string>();
        var thread = new Thread(() =>
        {
            try { ShootFixtures(directory, written, controlsOnly); }
            catch (Exception exception) { failure = exception; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        foreach (string file in written) Console.WriteLine("WROTE " + file);
        if (failure is not null) { Console.Error.WriteLine(failure); return 1; }
        return 0;
    }

    private static void ShootFixtures(string directory, List<string> written, bool controlsOnly)
    {
        EnsureApplication();
        UiText.Instance.Language = UiLanguage.English;

        void Shoot(ResourceManagerModel model, string name, string section, string caption, double width = 1280, double height = 720, Action<ResourceManagerWindow>? prepare = null)
        {
            var window = new ResourceManagerWindow(model)
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false,
                Width = width, Height = height
            };
            window.Show();
            window.ShowSection(section);
            prepare?.Invoke(window);
            window.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            var root = (FrameworkElement)window.Content;
            int w = (int)Math.Ceiling(root.ActualWidth), h = (int)Math.Ceiling(root.ActualHeight);
            var content = new RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            content.Render(root);
            const int band = 30;
            var visual = new System.Windows.Media.DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE9, 0xB4, 0x4C)), null, new Rect(0, 0, w, band));
                var text = new System.Windows.Media.FormattedText("SYNTHETIC FIXTURE — not live data · " + caption,
                    System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new System.Windows.Media.Typeface("Segoe UI Semibold"), 13,
                    System.Windows.Media.Brushes.Black, 1.0);
                dc.DrawText(text, new Point(10, (band - text.Height) / 2));
                dc.DrawRectangle(window.Background, null, new Rect(0, band, w, h));   // the window's own background
                dc.DrawImage(content, new Rect(0, band, w, h));
            }
            var labelled = new RenderTargetBitmap(w, h + band, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            labelled.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(labelled));
            string path = System.IO.Path.Combine(directory, name + ".png");
            using (var stream = System.IO.File.Create(path)) encoder.Save(stream);
            written.Add(path);
            window.Close();
        }

        if (controlsOnly)
        {
            foreach (UiLanguage language in new[] { UiLanguage.English, UiLanguage.Portuguese })
            {
                UiText.Instance.Language = language;
                var (lab, identities, _) = Fleet();
                lab.At = DateTimeOffset.UtcNow;
                var preferences = new PokeQuad.Resources.Policy.ResourceControlPreferences(PokeQuad.Resources.Policy.ResourceControlPreferences.CurrentVersion, PokeQuad.Resources.Policy.PolicyMode.Balanced,
                    PokeQuad.Resources.Policy.MemoryBudgetKind.Custom, 0.75m, false);
                var feed = new ResourcePolicyTests.FakeFeed();
                var sessions = new ResourcePolicyTests.FakeSessions();
                sessions.Facts.AddRange(lab.Sessions.Select(owner => new PokeQuad.Resources.Policy.PolicySessionFact(owner.ProfileId,
                    owner.SessionId, owner.EnvironmentId, owner.State, owner.Presence, false)));
                using var policy = new PokeQuad.Resources.Policy.ResourcePolicyService(feed, sessions, new ResourcePolicyTests.FakeClock());
                policy.ApplyPreferences(preferences);
                policy.Start();
                feed.Publish(lab.Sampler.Sample());
                using var model = new ResourceManagerModel(feed, identities, () => lab.At, policy,
                    preferences, savePreferences: _ => true);
                Shoot(model, language == UiLanguage.English ? "resource-controls-en" : "resource-controls-pt-br",
                    "Modes", language == UiLanguage.English ? "resource controls" : "controles de recursos", 1120, 760);
            }
            return;
        }

        // 07 partial: one renderer unreadable (RAM/commit partial) and a new process without a previous CPU reading.
        {
            var (lab, directory2, env) = Fleet();
            var (model, feed) = Measured(lab, directory2);
            lab.At += TimeSpan.FromSeconds(5);
            lab.Counters.Remove(3);
            lab.P(9, env["c"], MonitoredProcessKind.Renderer, 10 * MiB, created: Seconds(lab, -60));
            feed.Publish(lab.Sampler.Sample());
            Shoot(model, "fixture-07-partial-measurements-overview", "Overview", "partial RAM, commit and CPU coverage");
            Shoot(model, "fixture-07b-partial-measurements-accounts", "Accounts", "partial account rows");
        }
        // 08 faulted account among healthy accounts, with a current and an earlier incident.
        {
            var (lab, directory2, env) = Fleet();
            Guid d = lab.Env();
            lab.Owner("acct-d", "game-2", d, SessionState.Faulted, SessionPresence.Background);
            directory2.Accounts["acct-d"] = "Dune";
            lab.Journal.Record(DateTimeOffset.UtcNow.AddDays(-2), "acct-c", Guid.NewGuid(), Guid.NewGuid(), CoreWebView2ProcessFailedKind.GpuProcessExited);
            lab.Journal.Record(DateTimeOffset.UtcNow, "acct-d", Guid.NewGuid(), d, CoreWebView2ProcessFailedKind.BrowserProcessExited);
            var (model, _) = Measured(lab, directory2);
            Shoot(model, "fixture-08-faulted-among-healthy-accounts", "Accounts", "one failed account, three healthy");
            Shoot(model, "fixture-08b-faulted-games", "Games", "failed account inside its game");
            Shoot(model, "fixture-08c-incidents-diagnostics", "Diagnostics", "current and earlier incidents");
        }
        // 09 unknown pressure: no Windows memory telemetry.
        {
            var (lab, directory2, _) = Fleet();
            lab.System = null;
            var (model, _) = Measured(lab, directory2);
            Shoot(model, "fixture-09-unknown-pressure", "Overview", "Windows memory telemetry unavailable");
        }
        // 11 sixteen synthetic accounts in four games (500 saved), long names.
        {
            var lab = new Lab(census: false, system: true);
            lab.System = new SystemMemoryInfo(32L << 30, 12L << 30, 30L << 30, 64L << 30, 62, false);
            lab.P(1, null, MonitoredProcessKind.Host, 150 * MiB);
            var directory2 = new Directory { SessionLimit = 16, SavedAccounts = 500 };
            int pid = 10;
            for (int i = 0; i < 16; i++)
            {
                string game = $"game-{i % 4}";
                Guid environment = lab.Account($"acct-{i:00}", game, presence: i < 4 ? SessionPresence.Visible : SessionPresence.Background);
                lab.P(pid++, environment, MonitoredProcessKind.Browser, (60 + i) * MiB);
                lab.P(pid, environment, MonitoredProcessKind.Renderer, (200 + 37 * i) * MiB);
                lab.SetCpu(pid++, 0);
                directory2.Accounts[$"acct-{i:00}"] = i == 5 ? "Synthetic account 06 with a deliberately long display name for truncation" : $"Synthetic account {i + 1:00}";
                directory2.Games[game] = new($"Synthetic game {i % 4 + 1}", $"G{i % 4 + 1}", i % 4);
            }
            var feed = new Feed();
            var model = new ResourceManagerModel(feed, directory2, () => lab.At);
            model.Attach();
            feed.Publish(lab.Sampler.Sample());
            lab.At += TimeSpan.FromSeconds(5);
            // Realistic CPU: 4 logical processors × 5 s = 20 s available; 6 s used in total (30 %).
            for (int i = 0; i < 16; i++) lab.SetCpu(11 + 2 * i, i % 4 == 0 ? 1 : i == 5 ? 2 : 0);
            feed.Publish(lab.Sampler.Sample());
            Shoot(model, "fixture-11-sixteen-accounts", "Accounts", "16 synthetic sessions, 500 saved accounts");
            Shoot(model, "fixture-11b-sixteen-accounts-games", "Games", "16 synthetic sessions in 4 games");
            Shoot(model, "fixture-11c-sixteen-accounts-overview", "Overview", "16 synthetic sessions");
            UiText.Instance.Language = UiLanguage.Portuguese;
            Shoot(model, "fixture-12-sixteen-accounts-pt-br", "Accounts", "Português (Brasil)");
            UiText.Instance.Language = UiLanguage.English;
            Shoot(model, "fixture-13-compact-680x480", "Accounts", "compact 680×480", 680, 480);
            Shoot(model, "fixture-15-1920x1080", "Games", "1920×1080", 1920, 1080);
            model.Dispose();
        }
        // Shared and unattributed processes in Diagnostics.
        {
            var lab = new Lab();
            lab.P(1, null, MonitoredProcessKind.Host, 150 * MiB);
            Guid a = lab.Account("a", "g");
            lab.P(2, a, MonitoredProcessKind.Browser, 220 * MiB);
            Guid b = lab.Account("b", "g");
            lab.P(3, b, MonitoredProcessKind.Browser, 175 * MiB);
            lab.Processes.Add(new(4, MonitoredProcessKind.Gpu, null, a));
            lab.Processes.Add(new(4, MonitoredProcessKind.Gpu, null, b));
            lab.Counter(4, 90 * MiB, lab.FileTime - 60 * TimeSpan.TicksPerSecond);
            lab.P(5, lab.Env(), MonitoredProcessKind.Utility, 25 * MiB);
            var directory2 = new Directory();
            directory2.Accounts["a"] = "Aurora";
            directory2.Accounts["b"] = "Bastion";
            directory2.Games["g"] = new("Synthetic game", "SG", 3);
            var model = new ResourceManagerModel(null, directory2, () => lab.At);
            model.Apply(lab.Sampler.Sample());
            Shoot(model, "fixture-16-shared-and-unattributed", "Diagnostics", "a shared GPU process and an unowned helper");
        }
        // Phase 5E.1 shadow policy section (injected pressure; nothing is written to any browser).
        {
            void ToShadow(ResourceManagerWindow window)
            {
                window.UpdateLayout();
                var scroller = (ScrollViewer)window.FindName("ModesSection");
                FrameworkElement card = Visuals(window).OfType<FrameworkElement>()
                    .First(element => System.Windows.Automation.AutomationProperties.GetAutomationId(element) == "ShadowPolicy");
                scroller.ScrollToVerticalOffset(card.TranslatePoint(new Point(0, 0), (UIElement)scroller.Content).Y - 40);
                window.UpdateLayout();
            }
            var (idle, idleService, _) = ShadowFixture(seconds: 60);
            Shoot(idle, "fixture-17-shadow-policy-no-pressure", "Modes", "shadow policy, no pressure: Conservative would act, Balanced would not", 1280, 900, ToShadow);
            idleService.Dispose();
            var (pressured, service, _) = ShadowFixture(seconds: 180, pressureFrom: 0);
            Shoot(pressured, "fixture-18-shadow-policy-injected-pressure", "Modes", "shadow policy, injected 88 % physical load", 1280, 900, ToShadow);
            UiText.Instance.Language = UiLanguage.Portuguese;
            Shoot(pressured, "fixture-19-shadow-policy-pt-br", "Modes", "shadow policy, Português (Brasil)", 1280, 900, ToShadow);
            UiText.Instance.Language = UiLanguage.English;
            Shoot(pressured, "fixture-20-shadow-policy-compact", "Modes", "shadow policy, compact 680×480", 680, 480, ToShadow);
            service.Dispose();
        }
    }
}
