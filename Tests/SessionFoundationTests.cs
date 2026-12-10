using PokeQuad.Config;
using PokeQuad.Services;
using PokeQuad.Sessions;

/// <summary>
/// DRIFTR 2.0 Phase 1 session foundation. No WebView2 is created: environments are fakes, so these tests
/// prove the lifecycle rules (limits, duplicates, cleanup, ownership) independently of the browser runtime.
/// Every folder used is synthetic and lives under the test root.
/// </summary>
static class SessionFoundationTests
{
    public static async Task RunAsync(string root)
    {
        TestGameDefinitions();
        TestLegacyRegistryMatchesExistingProfileLayout(Path.Combine(root, "legacy"));
        TestRegistryRejectsSharedStorageAndDuplicates(Path.Combine(root, "registry"));
        TestEntitlementLimitAndNoUltra(Path.Combine(root, "limit"));
        TestDuplicateSessionsAreRejected(Path.Combine(root, "duplicate"));
        TestLifecycleTransitionsReleaseOnlyAtTheEnd(Path.Combine(root, "lifecycle"));
        TestEntitlementChangesApplyToNewStartsOnly(Path.Combine(root, "downgrade"));
        TestShutdownRefusesNewSessions(Path.Combine(root, "shutdown"));
        TestUiThreadAffinity(Path.Combine(root, "ui-thread"));
        TestLayoutSlotsNeverTouchSessions(Path.Combine(root, "layout"));
        await TestEnvironmentPoolOwnershipAsync(Path.Combine(root, "pool"));
    }

    static void TestGameDefinitions()
    {
        GameDefinition game = GameDefinition.FromAppConfig();
        Assert(game.Id == GameDefinition.DefaultId && game.HomeUri.AbsoluteUri == new Uri(AppConfig.BrowserHomeUrl).AbsoluteUri,
            "The Phase 1 game definition is the configured DRIFTR home URL.");
        Assert(GameDefinition.Create("other", "Other", "https://example.com/play").HomeUri.Host == "example.com",
            "A game definition accepts an absolute HTTPS URL.");
        foreach (string bad in new[] { "javascript:alert(1)", "https://user:pw@example.com/", "relative/path", "file:///C:/x.html" })
            AssertThrows<ArgumentException>(() => GameDefinition.Create("bad", "Bad", bad));
        Assert(true, "Game definitions reject script, credential-bearing, relative and (outside diagnostics) file URLs.");
        AssertThrows<ArgumentException>(() => GameDefinition.Create("bad id!", "Bad", "https://example.com/"));
        Assert(true, "Game ids are restricted to safe characters.");
    }

    static void TestLegacyRegistryMatchesExistingProfileLayout(string root)
    {
        ProfileRegistry registry = ProfileRegistry.CreateLegacy();
        for (int slot = 1; slot <= 4; slot++)
        {
            SavedProfile profile = registry.ForLegacySlot(slot)!;
            Assert(profile.Id == $"legacy-account-{slot}" && profile.Storage is LegacyEnvironmentStorage &&
                   profile.Storage.ProfileName is null &&
                   string.Equals(profile.Storage.UserDataFolder, Path.GetFullPath(AppConfig.GetProfileDirectory(slot)),
                       StringComparison.OrdinalIgnoreCase),
                $"Legacy Account{slot} maps to its existing folder and default WebView2 profile.");
        }

        ProfileRegistry synthetic = ProfileRegistry.CreateLegacy(slot => Path.Combine(root, $"Account{slot}"));
        Assert(synthetic.Profiles.Count == 4 && !Directory.Exists(root),
            "Building the profile registry creates, moves and renames nothing on disk.");
        Assert(registry.Profiles.Select(p => p.Storage.EnvironmentKey).Distinct().Count() == 4,
            "Each legacy account keeps its own environment key (one environment per account, as in 1.x).");
    }

    static void TestRegistryRejectsSharedStorageAndDuplicates(string root)
    {
        var registry = ProfileRegistry.CreateLegacy(slot => Path.Combine(root, $"Account{slot}"));
        AssertThrows<InvalidOperationException>(() => registry.Add(new SavedProfile("alias", "Alias", "default",
            new LegacyEnvironmentStorage(Path.Combine(root, "ACCOUNT1") + Path.DirectorySeparatorChar), null)));
        Assert(true, "A second profile can never point at an existing profile's folder (case and trailing separator ignored).");
        AssertThrows<InvalidOperationException>(() => registry.Add(new SavedProfile("legacy-account-2", "Dup", "default",
            new LegacyEnvironmentStorage(Path.Combine(root, "Other")), null)));
        Assert(true, "Profile ids are unique.");

        string group = Path.Combine(root, "GroupA");
        registry.Add(new SavedProfile("shared-1", "Shared 1", "default", new SharedEnvironmentStorage("group-a", group, "Main"), null));
        AssertThrows<InvalidOperationException>(() => registry.Add(new SavedProfile("shared-2", "Shared 2", "default",
            new SharedEnvironmentStorage("group-a", group, "MAIN"), null)));
        Assert(true, "Named profiles in one shared folder are unique case-insensitively (as WebView2 compares them).");
        registry.Add(new SavedProfile("shared-3", "Shared 3", "default", new SharedEnvironmentStorage("group-a", group, "Alt"), null));
        Assert(registry.Find("shared-3")!.Storage.EnvironmentKey == registry.Find("shared-1")!.Storage.EnvironmentKey,
            "Different named profiles in one group share an environment key.");
        foreach (string badName in new[] { "", "has space", "dot.", new string('a', 65), "../escape" })
            AssertThrows<ArgumentException>(() => new SharedEnvironmentStorage("g", group, badName));
        AssertThrows<ArgumentException>(() => new LegacyEnvironmentStorage("relative\\folder"));
        Assert(true, "Unsafe WebView2 profile names and relative folders are rejected.");
    }

    static void TestEntitlementLimitAndNoUltra(string root)
    {
        var (registry, manager, _) = Build(root, maxSessions: 4, extraProfiles: 2);
        foreach (int slot in new[] { 1, 2, 3, 4 })
            Assert(manager.TryBeginStart(SavedProfile.LegacyId(slot), out _) == SessionStartDecision.Started, $"Session {slot} of 4 starts.");
        Assert(manager.TryBeginStart("extra-1", out SessionHandle? fifth) == SessionStartDecision.LimitReached && fifth is null,
            "A fifth session is refused: the four-session maximum holds for any profile.");
        Assert(manager.ActiveCount == 4, "Refused starts leave no trace.");

        var (_, ultra, _) = Build(root + "-ultra", maxSessions: 16, extraProfiles: 2);
        Assert(ultra.MaxSessions == 4, "Server values above 4 are normalised to 4 (no ULTRA entitlement exists).");

        var (_, free, _) = Build(root + "-free", maxSessions: 1, extraProfiles: 0);
        Assert(free.TryBeginStart(SavedProfile.LegacyId(2), out _) == SessionStartDecision.ProfileNotEntitled,
            "A free entitlement cannot start Account 2 (1.x account-slot rule kept).");
        Assert(free.TryBeginStart(SavedProfile.LegacyId(1), out _) == SessionStartDecision.Started, "A free entitlement starts Account 1.");
        Assert(free.TryBeginStart("missing", out _) == SessionStartDecision.UnknownProfile, "Unknown profiles never start.");
        _ = registry;
    }

    static void TestDuplicateSessionsAreRejected(string root)
    {
        var (_, manager, _) = Build(root, maxSessions: 4, extraProfiles: 0);
        string id = SavedProfile.LegacyId(1);
        manager.TryBeginStart(id, out SessionHandle? first);
        Assert(manager.TryBeginStart(id, out SessionHandle? duplicate) == SessionStartDecision.AlreadyActive && duplicate is null,
            "A profile that is starting cannot be opened a second time.");
        first!.MarkRunning();
        Assert(manager.TryBeginStart(id, out _) == SessionStartDecision.AlreadyActive, "A running profile cannot be opened a second time.");
        first.MarkFaulted();
        Assert(manager.TryBeginStart(id, out _) == SessionStartDecision.AlreadyActive,
            "A profile whose browser crashed stays claimed until its panel is closed or repaired.");
        first.BeginStop();
        Assert(manager.TryBeginStart(id, out _) == SessionStartDecision.AlreadyActive,
            "A stopping profile stays claimed while its browser process may still hold the folder.");
        first.MarkStopped();
        Assert(manager.TryBeginStart(id, out SessionHandle? again) == SessionStartDecision.Started && again!.Id != first.Id,
            "After a stop completes the profile can start a new session.");
    }

    static void TestLifecycleTransitionsReleaseOnlyAtTheEnd(string root)
    {
        var (_, manager, _) = Build(root, maxSessions: 4, extraProfiles: 0);
        var events = new List<SessionState>();
        manager.SessionStateChanged += (_, handle) => events.Add(handle.State);
        manager.TryBeginStart(SavedProfile.LegacyId(1), out SessionHandle? handle);
        handle!.MarkRunning();
        handle.BeginStop();
        handle.MarkStopped();
        handle.MarkStopped();
        Assert(events.SequenceEqual(new[] { SessionState.Starting, SessionState.Running, SessionState.Stopping, SessionState.Stopped }),
            "A session moves Starting -> Running -> Stopping -> Stopped, and a second stop is a no-op.");
        AssertThrows<InvalidOperationException>(() => handle.MarkRunning());
        Assert(manager.ActiveCount == 0, "A stopped session cannot be revived; a new one must be started.");

        manager.TryBeginStart(SavedProfile.LegacyId(2), out SessionHandle? failed);
        failed!.MarkFailed("TimeoutException");
        Assert(failed.State == SessionState.Failed && failed.FailureReason == "TimeoutException" && manager.ActiveCount == 0,
            "A failed start releases its profile and records only the failure type.");
    }

    static void TestEntitlementChangesApplyToNewStartsOnly(string root)
    {
        var (_, manager, _) = Build(root, maxSessions: 4, extraProfiles: 0);
        manager.TryBeginStart(SavedProfile.LegacyId(1), out SessionHandle? one);
        manager.TryBeginStart(SavedProfile.LegacyId(3), out SessionHandle? three);
        one!.MarkRunning(); three!.MarkRunning();
        manager.UpdateMaxSessions(1);
        Assert(three.State == SessionState.Running && manager.ActiveCount == 2,
            "Lowering the entitlement never terminates a running session (1.x behaviour).");
        Assert(manager.TryBeginStart(SavedProfile.LegacyId(2), out _) == SessionStartDecision.ProfileNotEntitled,
            "After a downgrade, locked accounts cannot start.");
        three.BeginStop(); three.MarkStopped();
        Assert(manager.TryBeginStart(SavedProfile.LegacyId(3), out _) == SessionStartDecision.ProfileNotEntitled,
            "A stopped session above the new limit cannot be restarted.");
        manager.UpdateMaxSessions(4);
        Assert(manager.TryBeginStart(SavedProfile.LegacyId(3), out _) == SessionStartDecision.Started, "An upgrade unlocks it again.");
    }

    static void TestShutdownRefusesNewSessions(string root)
    {
        var (_, manager, _) = Build(root, maxSessions: 4, extraProfiles: 0);
        manager.TryBeginStart(SavedProfile.LegacyId(1), out SessionHandle? running);
        running!.MarkRunning();
        manager.BeginShutdown();
        Assert(manager.TryBeginStart(SavedProfile.LegacyId(2), out _) == SessionStartDecision.ShuttingDown,
            "Once the window is closing no panel can start a session.");
        running.BeginStop(); running.MarkStopped();
        Assert(manager.ActiveCount == 0, "Shutdown ends with every profile released.");
    }

    static void TestUiThreadAffinity(string root)
    {
        var ui = new FakeUiThread();
        var registry = ProfileRegistry.CreateLegacy(slot => Path.Combine(root, $"Account{slot}"));
        var manager = new SessionManager(registry, 4, ui);
        manager.TryBeginStart(SavedProfile.LegacyId(1), out SessionHandle? handle);
        ui.OnUiThread = false;
        AssertThrows<InvalidOperationException>(() => manager.TryBeginStart(SavedProfile.LegacyId(2), out _));
        AssertThrows<InvalidOperationException>(() => handle!.MarkRunning());
        AssertThrows<InvalidOperationException>(() => manager.UpdateMaxSessions(1));
        ui.OnUiThread = true;
        Assert(handle!.State == SessionState.Starting && manager.ActiveCount == 1,
            "Session state changes off the UI thread are refused and change nothing.");
    }

    static void TestLayoutSlotsNeverTouchSessions(string root)
    {
        var (_, manager, _) = Build(root, maxSessions: 4, extraProfiles: 0);
        var slots = new LayoutSlots();
        manager.TryBeginStart(SavedProfile.LegacyId(1), out SessionHandle? one);
        one!.MarkRunning();
        slots.ReplaceAll(new string?[] { SavedProfile.LegacyId(1), SavedProfile.LegacyId(2), SavedProfile.LegacyId(3), SavedProfile.LegacyId(4) });
        slots.ReplaceAll(new string?[] { SavedProfile.LegacyId(2) });
        slots.Assign(1, SavedProfile.LegacyId(1));
        slots.Clear(1);
        slots.ReplaceAll(Array.Empty<string?>());
        Assert(manager.ActiveCount == 1 && one.State == SessionState.Running,
            "Showing, moving and clearing layout slots never creates or stops a session.");
        AssertThrows<InvalidOperationException>(() => slots.ReplaceAll(new string?[] { "a", "a" }));
        slots.Assign(0, "a");
        AssertThrows<InvalidOperationException>(() => slots.Assign(2, "a"));
        Assert(slots.SlotOf("a") == 0, "A profile is shown in at most one slot.");
        AssertThrows<ArgumentOutOfRangeException>(() => slots.Assign(4, "b"));
        Assert(true, "There are at most four layout slots.");
    }

    static async Task TestEnvironmentPoolOwnershipAsync(string root)
    {
        var factory = new FakeEnvironmentFactory();
        var pool = new BrowserEnvironmentPool<FakeEnvironment>(factory);
        var a = new LegacyEnvironmentStorage(Path.Combine(root, "Account1"));
        var b = new LegacyEnvironmentStorage(Path.Combine(root, "Account2"));

        EnvironmentLease<FakeEnvironment> la = await pool.AcquireAsync(a);
        EnvironmentLease<FakeEnvironment> lb = await pool.AcquireAsync(b);
        Assert(!ReferenceEquals(la.Environment, lb.Environment) && pool.EnvironmentCount == 2 && factory.Created == 2,
            "Legacy profiles never share an environment.");
        la.Dispose(); la.Dispose();
        Assert(pool.EnvironmentCount == 1 && pool.LeaseCount(a.EnvironmentKey) == 0, "A lease is released once; extra disposals are ignored.");
        EnvironmentLease<FakeEnvironment> la2 = await pool.AcquireAsync(a);
        Assert(factory.Created == 3 && !ReferenceEquals(la2.Environment, la.Environment),
            "After the last lease is released the next start gets a fresh environment (1.x restart semantics).");

        factory.FailNext = true;
        var c = new LegacyEnvironmentStorage(Path.Combine(root, "Account3"));
        await AssertThrowsAsync<InvalidOperationException>(() => pool.AcquireAsync(c));
        Assert(pool.LeaseCount(c.EnvironmentKey) == 0 && pool.EnvironmentCount == 2, "A failed environment creation is not cached and leaks no lease.");
        EnvironmentLease<FakeEnvironment> lc = await pool.AcquireAsync(c);
        Assert(lc.Environment is not null, "Retrying after a failed creation works.");

        var gate = new TaskCompletionSource();
        factory.Gate = gate.Task;
        var shared = new SharedEnvironmentStorage("g", Path.Combine(root, "Group"), "One");
        var shared2 = new SharedEnvironmentStorage("g", Path.Combine(root, "Group"), "Two");
        int before = factory.Created;
        Task<EnvironmentLease<FakeEnvironment>> first = pool.AcquireAsync(shared);
        Task<EnvironmentLease<FakeEnvironment>> second = pool.AcquireAsync(shared2);
        gate.SetResult();
        var leases = await Task.WhenAll(first, second);
        Assert(factory.Created == before + 1 && ReferenceEquals(leases[0].Environment, leases[1].Environment) &&
               pool.LeaseCount(shared.EnvironmentKey) == 2,
            "Concurrent starts in one shared group create a single environment and hold two leases.");
        factory.Gate = null;
        lb.Dispose(); la2.Dispose(); lc.Dispose(); leases[0].Dispose(); leases[1].Dispose();
        Assert(pool.EnvironmentCount == 0, "Releasing every lease leaves the pool empty.");

        // A start that arrives after a creation failed, but before that creation's waiter has released it,
        // must not inherit the failure. The waiter's continuation is held in a queue to make this deterministic.
        var pending = new TaskCompletionSource<FakeEnvironment>();
        factory.Next = pending.Task;
        var d = new LegacyEnvironmentStorage(Path.Combine(root, "Account4"));
        var queue = new QueueSynchronizationContext();
        SynchronizationContext? previous = SynchronizationContext.Current;
        Task<EnvironmentLease<FakeEnvironment>> failing;
        SynchronizationContext.SetSynchronizationContext(queue);
        try { failing = pool.AcquireAsync(d); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        pending.SetException(new InvalidOperationException("synthetic environment failure"));
        Assert(!failing.IsCompleted && pool.LeaseCount(d.EnvironmentKey) == 1, "The failed creation's waiter has not released yet.");
        EnvironmentLease<FakeEnvironment> fresh = await pool.AcquireAsync(d);
        Assert(fresh.Environment is not null && pool.LeaseCount(d.EnvironmentKey) == 1,
            "A start after a failed creation gets a fresh environment instead of the stale failure.");
        queue.RunAll();
        await AssertThrowsAsync<InvalidOperationException>(() => failing);
        Assert(pool.LeaseCount(d.EnvironmentKey) == 1 && pool.EnvironmentCount == 1,
            "The failed waiter releases only its own entry; the fresh lease is untouched.");
        fresh.Dispose();
        Assert(pool.EnvironmentCount == 0, "Releasing the fresh lease leaves the pool empty.");
    }

    sealed class QueueSynchronizationContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _work = new();
        public override void Post(SendOrPostCallback d, object? state) => _work.Enqueue((d, state));
        public void RunAll()
        {
            while (_work.Count > 0) { var (callback, state) = _work.Dequeue(); callback(state); }
        }
    }

    // The SessionStarter tests moved with the starter itself: since Phase 3 the SessionOrchestrator is the only
    // start path, and DynamicSessionTests / LibraryWorkspaceTests cover failed, cancelled, ordered-stop,
    // repair-style replacement and shared-environment starts through it.

    // ---- helpers ----

    static (ProfileRegistry, SessionManager, FakeUiThread) Build(string root, int maxSessions, int extraProfiles)
    {
        var ui = new FakeUiThread();
        var registry = ProfileRegistry.CreateLegacy(slot => Path.Combine(root, $"Account{slot}"));
        for (int i = 1; i <= extraProfiles; i++)
            registry.Add(new SavedProfile($"extra-{i}", $"Extra {i}", "default",
                new SharedEnvironmentStorage("extra", Path.Combine(root, "Extra"), $"P{i}"), null));
        return (registry, new SessionManager(registry, maxSessions, ui), ui);
    }

    sealed class FakeUiThread : IUiThreadAccess
    {
        public bool OnUiThread { get; set; } = true;
        public bool CheckAccess() => OnUiThread;
    }

    sealed class FakeEnvironment(string folder)
    {
        public string Folder { get; } = folder;
    }

    sealed class FakeEnvironmentFactory : IBrowserEnvironmentFactory<FakeEnvironment>
    {
        public int Created { get; private set; }
        public bool FailNext { get; set; }
        public Task? Gate { get; set; }
        public Task<FakeEnvironment>? Next { get; set; }

        // Returns a queued creation task as is (not awaited here), so its completion state is visible to the pool at once.
        public Task<FakeEnvironment> CreateAsync(string userDataFolder)
        {
            if (Next is Task<FakeEnvironment> next)
            {
                Next = null;
                return next;
            }
            return CreateCoreAsync(userDataFolder);
        }

        private async Task<FakeEnvironment> CreateCoreAsync(string userDataFolder)
        {
            if (Gate is not null) await Gate;
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("synthetic environment failure");
            }
            Created++;
            return new FakeEnvironment(userDataFolder);
        }
    }

    static void AssertThrows<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    static async Task AssertThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS: {message}");
    }
}
