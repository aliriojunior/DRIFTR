using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using PokeQuad.Library;
using PokeQuad.Models;
using PokeQuad.Services;
using PokeQuad.Sessions;
using PokeQuad.Workspaces;
using static DynamicSessionTests;

/// <summary>
/// Phase 4D experimental capacity. Runs in every build. The session-layer checks use the in-memory fakes, so no
/// browser starts. The production build additionally proves the experimental fixture is absent; the
/// development-only capacity build proves the fixture fails closed and the grids are well-formed.
/// </summary>
static class CapacityTests
{
    private static int _checks;

    public static Task RunAsync(string root)
    {
        SingleThreadContext.Run(async () =>
        {
            TestProductionCapacityCannotBeRaised();
            await TestAuthenticatedUltraAsync(Path.Combine(root, "authenticated"));
            await TestProductionManagerStopsAtFourAsync(Path.Combine(root, "production-limit"));
            await TestSixteenSessionWorkspaceAcrossEntitlementsAsync(Path.Combine(root, "entitlements"));
            await TestBoundedConcurrentActivationAtCapacityAsync(Path.Combine(root, "bounded"));
            await TestConcurrentActivationAndDirectStartsNeverDuplicateAsync(Path.Combine(root, "duplicates"));
            await TestInitializationFailuresStayIsolatedAsync(Path.Combine(root, "failures"));
            await TestShutdownDuringInitializationReleasesEverythingAsync(Path.Combine(root, "shutdown"));
            await TestLayoutSwitchingAtSixteenKeepsBrowsersAsync(Path.Combine(root, "layouts"));
            await TestCaptureKeepsProductionSchemaAsync(Path.Combine(root, "capture"));
            await TestSixteenSessionRestorationAndMissingProfilesAsync(Path.Combine(root, "restoration"));
            await TestGridWorkspacePersistenceAsync(Path.Combine(root, "grid-persistence"));
            TestGridArrangementValidation();
            TestArrangementSchemaVersioning(Path.Combine(root, "schema"));
            TestPersistedDuplicateFavorites(Path.Combine(root, "favorites"));
#if DRIFTR_EXPERIMENTAL_CAPACITY
            TestExperimentalBuildContainsFixture();
            TestFixtureFailsClosed(Path.Combine(root, "fixture"));
            TestSessionGridPlacements();
#else
            TestProductionBuildExcludesFixture();
#endif
            TestPublishProfilesNeverEnableExperimentalCapacity();
        });
        Console.WriteLine($"Phase 4D capacity: {_checks} checks passed.");
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- production entitlement protection

    static void TestProductionCapacityCannotBeRaised()
    {
        foreach (int server in new[] { 5, 8, 12, 16, 64, int.MaxValue })
        {
            Check(EntitlementPolicy.NormalizeMaxSessions(server) == 4 && SessionCapacity.FromEntitlement(server) is { MaxSessions: 4, IsSynthetic: false },
                $"A server value of {server} sessions is normalized to the production PRO limit of 4.");
        }
        Check(SessionCapacity.FromEntitlement(1).MaxSessions == 1 && SessionCapacity.FromEntitlement(-16).MaxSessions == 1,
            "FREE and invalid values keep one session.");
        foreach (LayoutMode layout in Enum.GetValues<LayoutMode>())
            Check(EntitlementPolicy.CanUseLayout(layout, 16) == EntitlementPolicy.CanUseLayout(layout, 4),
                $"Layout {layout} has the same entitlement for 16 as for 4 (no production layout beyond QUAD).");
        Check(Enum.GetValues<LayoutMode>().Length == 4, "The persisted LayoutMode schema is still SOLO, DUO, THREE and QUAD.");
        Check(!EntitlementPolicy.CanUseAccount(5, 16) && !EntitlementPolicy.CanUseAccount(16, 16),
            "Production positions stop at 4 even for a raised server value.");
        var services = new SessionServices(GameDefinition.FromAppConfig(), ProfileRegistry.CreateLegacy(),
            new SessionManager(ProfileRegistry.CreateLegacy(), 4, new ThreadBoundUi()),
            new BrowserEnvironmentPool<Microsoft.Web.WebView2.Core.CoreWebView2Environment>(new WebView2EnvironmentFactory()));
        Check(services.Slots.SlotCount == LayoutSlots.DefaultSlotCount, "Production session services keep four layout slots by default.");
    }

    static async Task TestAuthenticatedUltraAsync(string root)
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new LicenseValidationResponse("ULTRA_LIFETIME", "ACTIVE", 16, 1, null, true, true);
        var monthly = owner with { Plan = "ULTRA_MONTHLY", ExpiresAt = now.AddDays(1) };
        foreach ((LicenseValidationResponse license, int limit) in new[] {
            (owner with { Plan = "FREE", MaxSessions = 1 }, 1),
            (owner with { Plan = "PRO_MONTHLY", MaxSessions = 4 }, 4),
            (owner with { Plan = "PRO_ANNUAL", MaxSessions = 4 }, 4),
            (owner with { Plan = "PRO_LIFETIME", MaxSessions = 4 }, 4),
            (owner, 16), (monthly, 16), (monthly with { Plan = "ULTRA_ANNUAL", ExpiresAt = now.AddDays(365) }, 16)
        })
            Check(EntitlementPolicy.AuthenticatedMaxSessions(license, true, now) == limit,
                $"The authenticated {license.Plan} entitlement allows {limit} sessions.");
        foreach (LicenseValidationResponse forged in new[] {
            owner with { Plan = "PRO_MONTHLY" }, owner with { Plan = "unrecognized" }, owner with { MaxSessions = 17 },
            owner with { Valid = false }, owner with { DeviceAuthorized = false }, owner with { Status = "REVOKED" },
            owner with { ExpiresAt = now.AddDays(1) }, monthly with { ExpiresAt = now }, monthly with { ExpiresAt = null },
            monthly with { Plan = "ULTRA_ANNUAL", ExpiresAt = now }, monthly with { Plan = "ULTRA_ANNUAL", ExpiresAt = null },
            monthly with { Plan = "ULTRA_ANNUAL", MaxSessions = 4 }, monthly with { Plan = "ULTRA_ANNUAL", MaxDevices = 2 }
        })
            Check(EntitlementPolicy.AuthenticatedMaxSessions(forged, true, now) == 1,
                "A malformed, expired, revoked or device-unauthorized ULTRA response fails closed.");
        Check(EntitlementPolicy.AuthenticatedMaxSessions(monthly with { Plan = "ULTRA_ANNUAL" }, false, now) == 1,
            "ULTRA_ANNUAL from a non-authoritative endpoint cannot raise capacity.");
        Check(BillingPolicy.GetPlanLabel(monthly with { Plan = "ULTRA_ANNUAL" }) == "DRIFTR ULTRA" &&
              BillingPolicy.GetPlanLabel(monthly) == "DRIFTR ULTRA",
            "ULTRA monthly, annual and prepaid entitlements show the same DRIFTR ULTRA label.");
        Check(EntitlementPolicy.AuthenticatedMaxSessions(owner, false, now) == 1,
            "ULTRA from a non-authoritative endpoint cannot raise capacity.");
        SessionCapacity authenticated = SessionCapacity.FromAuthenticatedLicense(owner, true);
        Check(authenticated is { MaxSessions: 16, IsSynthetic: false }, "ULTRA capacity is a commercial entitlement.");
        foreach (int size in new[] { 1, 4, 8, 12, 16 })
        {
            Fixture h = CreateFixture(Path.Combine(root, $"fixture-{size}"), authenticated);
            Check((await h.Activation.ActivateAsync(h.Arrangement(size), CancellationToken.None)).Succeeded &&
                h.Sessions.ActiveCount == size && h.Pool.EnvironmentCount == size,
                $"Authenticated ULTRA runs {size} isolated sessions, including background sessions.");
            foreach (SessionGrid grid in Enum.GetValues<SessionGrid>())
            {
                var arrangement = GridArrangement(h, SessionGridLayout.ToArrangement(grid), Math.Min(size, (int)grid));
                arrangement = arrangement with { Sessions = arrangement.Sessions.Take(size).ToArray() };
                ActivationResult applied = await h.Activation.ActivateAsync(arrangement, CancellationToken.None);
                Check(applied.Succeeded && applied.Plan.Start.Count == 0 && h.Hosts.Created.Count == size,
                    $"The {grid} grid reuses every browser for a {size}-session workspace.");
            }
            if (size == 16)
            {
                h.Sessions.UpdateCapacity(SessionCapacity.FromAuthenticatedLicense(owner with { Plan = "PRO_MONTHLY", MaxSessions = 4 }, true));
                ActivationPlan downgrade = h.Activation.Plan(h.Arrangement(16));
                Check(h.Sessions.ActiveCount == 16 && h.Sessions.MaxSessions == 4 &&
                    h.Hosts.Created.All(host => !host.Closed) &&
                    downgrade.Problems.Any(problem => problem.Issue == ActivationIssue.Capacity),
                    "An authenticated downgrade reports a capacity conflict and keeps all sessions open.");
            }
            await h.ShutdownAsync();
        }
    }

    static async Task TestProductionManagerStopsAtFourAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(16), syntheticProfiles: 16, slotCount: 16);
        SessionOperationResult[] results = await Task.WhenAll(h.Ids.Select(id => h.Orchestrator.StartAsync(id)));
        Check(results.Count(result => result.Succeeded) == 4 &&
              results.Count(result => result.Decision == SessionStartDecision.LimitReached) == 12 &&
              h.Sessions.ActiveCount == 4 && h.Hosts.Created.Count == 4 && h.Pool.EnvironmentCount == 4,
            "Sixteen simultaneous starts under a production entitlement stop at 4, before any extra browser is created.");
        await h.ShutdownAndVerifyAsync(quiet: true);
    }

    // ---------------------------------------------------------------- workspaces at different entitlements

    sealed class Fixture
    {
        public required GameLibrary Library { get; init; }
        public required ProfileRegistry Registry { get; init; }
        public required SessionManager Sessions { get; init; }
        public required FakeHostFactory Hosts { get; init; }
        public required BrowserEnvironmentPool<FakeEnvironment> Pool { get; init; }
        public required SessionWorkspace<FakeEnvironment> Workspace { get; init; }
        public required ArrangementActivation<FakeEnvironment> Activation { get; init; }
        public required IReadOnlyList<ArrangementSession> Accounts { get; init; }
        public required IReadOnlyList<LibraryGame> Games { get; init; }
        public required FakeExitObserver Exits { get; init; }

        public SessionArrangement Arrangement(int count) => new(LayoutMode.Quad, 1, 1, 2, DuoOrientation.Horizontal,
            ThreeSessionLayout.ThreeLargeLeft, 1, Accounts.Take(count).ToArray());

        public async Task ShutdownAsync()
        {
            Hosts.ReleaseAll();
            await Workspace.ShutdownAsync();
            if (Sessions.ActiveCount != 0 || Pool.EnvironmentCount != 0 || Hosts.Created.Any(host => !host.Closed))
                throw new InvalidOperationException("FAIL: capacity fixture shutdown left a session, environment or browser.");
        }
    }

    /// <summary>Four synthetic games with four accounts each: positions 1-4 visible, the other twelve in the background.</summary>
    static Fixture CreateFixture(string root, SessionCapacity capacity, int slots = 16, int accounts = 16)
    {
        var library = new GameLibrary(LegacyLibraryMapping.CreateInitial(null));
        LibraryGame[] games = Enumerable.Range(1, 4).Select(index => library.AddGame($"Capacity game {index}", $"http://127.0.0.1:{9300 + index}/")).ToArray();
        ProfileRegistry registry = ProfileRegistry.CreateLegacy(slot => Path.Combine(root, $"Account{slot}"));
        var entries = new List<ArrangementSession>();
        for (int index = 0; index < accounts; index++)
        {
            LibraryGame game = games[index % games.Length];
            LibraryProfile profile = library.AddProfile(game.Id, $"Synthetic {index + 1}");
            registry.Add(LegacyLibraryMapping.ToSavedProfile(profile, root, slot => Path.Combine(root, $"Account{slot}")));
            entries.Add(new ArrangementSession(profile.Id, game.Id, index < 4 ? index + 1 : null));
        }
        var sessions = new SessionManager(registry, capacity, new ThreadBoundUi());
        var hosts = new FakeHostFactory();
        var pool = new BrowserEnvironmentPool<FakeEnvironment>(new FakeEnvironmentFactory());
        var exits = new FakeExitObserver();
        var workspace = new SessionWorkspace<FakeEnvironment>(new(sessions, pool, new LayoutSlots(slots), hosts, exits));
        return new Fixture
        {
            Library = library, Registry = registry, Sessions = sessions, Hosts = hosts, Pool = pool, Workspace = workspace,
            Activation = new ArrangementActivation<FakeEnvironment>(workspace, library), Accounts = entries, Games = games,
            Exits = exits
        };
    }

    static async Task TestSixteenSessionWorkspaceAcrossEntitlementsAsync(string root)
    {
        foreach ((SessionCapacity capacity, string label) in new[]
                 { (SessionCapacity.FromEntitlement(1), "FREE"), (SessionCapacity.FromEntitlement(4), "PRO") })
        {
            Fixture f = CreateFixture(Path.Combine(root, label), capacity, slots: 4);
            SessionArrangement sixteen = f.Arrangement(16);
            Check(sixteen.IsValid(), $"A 16-session workspace (4 visible, 12 background) is valid in the production schema ({label}).");
            ActivationPlan plan = f.Activation.Plan(sixteen);
            Check(!plan.CanApply && plan.RequiredCapacity == 16 && plan.Limit == capacity.MaxSessions &&
                  plan.Problems.Any(problem => problem.Issue == ActivationIssue.Capacity),
                $"{label}: the planner reports a capacity conflict for a 16-session workspace (limit {capacity.MaxSessions}).");
            ActivationResult refused = await f.Activation.ActivateAsync(sixteen, CancellationToken.None);
            Check(!refused.Succeeded && refused.Applied == 0 && f.Sessions.ActiveCount == 0 && f.Hosts.Created.Count == 0,
                $"{label}: activating it starts nothing and bypasses no entitlement.");
            await f.ShutdownAsync();
        }

        Fixture g = CreateFixture(Path.Combine(root, "synthetic"), SessionCapacity.SyntheticForDiagnostics(16));
        g.Activation.StartConcurrency = 4;
        SessionArrangement target = g.Arrangement(16);
        ActivationResult started = await g.Activation.ActivateAsync(target, CancellationToken.None, g.Activation.Plan(target));
        SessionCounts counts = g.Sessions.Counts();
        Check(started.Succeeded && started.Applied == 16 && counts is { Active: 16, Running: 16 } && g.Hosts.Created.Count == 16 &&
              g.Pool.EnvironmentCount == 16 && Enumerable.Range(1, 4).All(position => g.Workspace.ProfileAt(position) == target.Sessions[position - 1].ProfileId) &&
              target.Sessions.Skip(4).All(item => g.Workspace.PositionOf(item.ProfileId) is null),
            "A synthetic capacity of 16 activates the 16-session workspace: positions 1-4 visible, 12 in the background.");
        string[] folders = target.Sessions.Select(item => g.Workspace.Orchestrator.LeaseOf(item.ProfileId)!.Environment.Folder).ToArray();
        Check(folders.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 16,
            "Each of the 16 synthetic accounts has its own browser environment and storage folder.");
        SessionArrangement captured = g.Activation.Capture(LayoutMode.Quad, 1, 1, 2, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 1);
        Check(captured.IsValid() && captured.Sessions.ToHashSet().SetEquals(target.Sessions),
            "Saving the running 16 sessions reproduces the same visible and background arrangement.");
        ActivationResult again = await g.Activation.ActivateAsync(target, CancellationToken.None);
        Check(again.Succeeded && again.Plan.Reuse.Count == 16 && again.Plan.Start.Count == 0 && g.Hosts.Created.Count == 16,
            "Activating it again reuses all 16 running browsers and creates none.");

        g.Sessions.UpdateCapacity(SessionCapacity.SyntheticForDiagnostics(8));
        Check(g.Sessions.Counts() is { Active: 16, OverLimit: 8 } && g.Hosts.Created.All(host => !host.Closed) &&
              g.Sessions.OverLimitSessions.Count == 8 && g.Sessions.CanStart(g.Accounts[0].ProfileId) == SessionStartDecision.AlreadyActive,
            "Lowering the capacity from 16 to 8 stops nothing and reports the 8 sessions above the limit.");
        g.Sessions.UpdateCapacity(SessionCapacity.FromEntitlement(4));
        ActivationPlan downgraded = g.Activation.Plan(g.Arrangement(16));
        Check(downgraded.Reuse.Count == 16 && downgraded.Start.Count == 0 && !downgraded.CanApply &&
              downgraded.Problems.Any(problem => problem.Issue == ActivationIssue.Capacity) && g.Sessions.ActiveCount == 16 &&
              g.Hosts.Created.All(host => !host.Closed),
            "After a downgrade to PRO the planner reports the capacity conflict, plans no start and stops none of the 16 sessions.");
        await g.ShutdownAsync();
    }

    static async Task TestBoundedConcurrentActivationAtCapacityAsync(string root)
    {
        Fixture f = CreateFixture(root, SessionCapacity.SyntheticForDiagnostics(16), accounts: 18);
        f.Activation.StartConcurrency = 4;
        SessionArrangement sixteen = f.Arrangement(16);
        foreach (ArrangementSession item in sixteen.Sessions) f.Hosts.Gate(item.ProfileId);
        Task<ActivationResult> pending = f.Activation.ActivateAsync(sixteen, CancellationToken.None);
        await Task.Yield();
        Check(f.Sessions.Counts().Starting == 4 && f.Hosts.Created.Count == 4,
            "Bounded activation has at most 4 browsers initializing at once.");
        // Two direct starts take capacity while the activation is between batches.
        SessionOperationResult[] direct = new SessionOperationResult[2];
        Task<SessionOperationResult> extraA = f.Workspace.StartAsync(f.Accounts[16].ProfileId, background: true);
        Task<SessionOperationResult> extraB = f.Workspace.StartAsync(f.Accounts[17].ProfileId, background: true);
        bool exceeded = false;
        for (int round = 0; round < 500 && !pending.IsCompleted; round++)
        {
            f.Hosts.ReleaseAll();
            await Task.Yield();
            exceeded |= f.Sessions.ActiveCount > 16;
        }
        Check(pending.IsCompleted && !exceeded, "Capacity is never exceeded while the bounded batches complete.");
        direct[0] = await extraA;
        direct[1] = await extraB;
        ActivationResult result = await pending;
        Check(direct.All(item => item.Succeeded) && f.Sessions.ActiveCount == 16 &&
              result.Problems.Any(problem => problem.Issue == ActivationIssue.Capacity) &&
              f.Hosts.Created.Select(host => host.ProfileId).Distinct().Count() == f.Hosts.Created.Count,
            "When other starts take capacity mid-activation, the planner stops at the limit with a capacity problem and no duplicates.");
        Check(f.Hosts.Created.Count == 16 && f.Sessions.ActiveSessions.All(handle => handle.State == SessionState.Running),
            "Exactly 16 browsers exist; the activation created no browser beyond the reserved capacity.");
        await f.ShutdownAsync();
    }

    static async Task TestConcurrentActivationAndDirectStartsNeverDuplicateAsync(string root)
    {
        Fixture f = CreateFixture(root, SessionCapacity.SyntheticForDiagnostics(16));
        f.Activation.StartConcurrency = 4;
        SessionArrangement sixteen = f.Arrangement(16);
        foreach (ArrangementSession item in sixteen.Sessions) f.Hosts.Gate(item.ProfileId);
        Task<ActivationResult> first = f.Activation.ActivateAsync(sixteen, CancellationToken.None);
        ActivationResult overlap = await f.Activation.ActivateAsync(sixteen, CancellationToken.None);
        SessionOperationResult duplicate = await f.Workspace.StartAsync(sixteen.Sessions[0].ProfileId);
        Check(overlap.Problems.Single().Issue == ActivationIssue.Busy && duplicate.Decision == SessionStartDecision.AlreadyActive,
            "A second activation and a direct start of a starting profile are refused while 16 sessions initialize.");
        while (!first.IsCompleted) { f.Hosts.ReleaseAll(); await Task.Yield(); }
        Check((await first).Succeeded && f.Hosts.Created.Count == 16 &&
              f.Hosts.Created.Select(host => host.ProfileId).Distinct().Count() == 16,
            "Concurrent activation at 16 creates exactly one browser per saved profile.");
        await f.ShutdownAsync();
    }

    static async Task TestInitializationFailuresStayIsolatedAsync(string root)
    {
        Fixture f = CreateFixture(root, SessionCapacity.SyntheticForDiagnostics(16));
        f.Activation.StartConcurrency = 4;
        SessionArrangement sixteen = f.Arrangement(16);
        string[] failing = [sixteen.Sessions[2].ProfileId, sixteen.Sessions[7].ProfileId, sixteen.Sessions[13].ProfileId];
        foreach (string id in failing) f.Hosts.FailNext(id);
        ActivationResult result = await f.Activation.ActivateAsync(sixteen, CancellationToken.None);
        Check(!result.Succeeded && result.Problems.Count(problem => problem.Issue == ActivationIssue.Failed) == 3 &&
              f.Sessions.Counts() is { Active: 13, Running: 13 } && failing.All(id => f.Sessions.GetStatus(id) == ProfileSessionStatus.Failed),
            "Three synthetic initialization failures leave the other 13 sessions running and release their capacity.");
        Check(f.Hosts.Created.Where(host => !failing.Contains(host.ProfileId)).All(host => !host.Closed && !host.CleanedUp),
            "No unrelated browser was closed or cleaned up because another one failed.");
        foreach (string id in failing)
            Check((await f.Workspace.RetryAsync(id)).Succeeded, "A failed synthetic session can be retried individually.");
        Check(f.Sessions.Counts() is { Active: 16, Running: 16, Failed: 0 }, "After retries all 16 sessions run.");
        await f.ShutdownAsync();
    }

    static async Task TestShutdownDuringInitializationReleasesEverythingAsync(string root)
    {
        Fixture f = CreateFixture(root, SessionCapacity.SyntheticForDiagnostics(16));
        f.Activation.StartConcurrency = 4;
        SessionArrangement sixteen = f.Arrangement(16);
        foreach (ArrangementSession item in sixteen.Sessions.Take(8)) f.Hosts.Gate(item.ProfileId);
        Task<ActivationResult> pending = f.Activation.ActivateAsync(sixteen, CancellationToken.None);
        await Task.Yield();
        f.Exits.Hold = true;
        Task shutdown = f.Workspace.ShutdownAsync();
        f.Hosts.ReleaseAll();
        for (int round = 0; round < 50 && f.Exits.Requested < 4; round++) await Task.Yield();
        try
        {
            Check(!shutdown.IsCompleted && f.Exits.Requested == 4,
                "Shutdown waits for the browser process of each of the 4 sessions that were still initializing.");
            Check(f.Sessions.Counts() is { Active: 4, Starting: 4 },
                "Cancelled starts keep their session claims while synthetic browser exits are held.");
        }
        finally
        {
            f.Exits.ExitAll();
        }
        await shutdown;
        ActivationResult result = await pending;
        Check(result.Cancelled && f.Sessions.ActiveCount == 0 && f.Pool.EnvironmentCount == 0 && f.Hosts.Created.All(host => host.Closed) &&
              f.Hosts.Created.Count <= 8,
            "Shutdown during a 16-session activation cancels the remaining batches and releases every session and environment.");
    }

    static async Task TestLayoutSwitchingAtSixteenKeepsBrowsersAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.SyntheticForDiagnostics(16), syntheticProfiles: 16, slotCount: 16);
        foreach (string id in h.Ids) Check((await h.Orchestrator.StartAsync(id)).Succeeded, $"{id} starts in the background.");
        FakeHost[] hosts = h.Ids.Select(id => (FakeHost)h.Orchestrator.HostOf(id)!).ToArray();
        var random = new Random(20261205);
        for (int step = 0; step < 400; step++)
        {
            string id = h.Ids[random.Next(h.Ids.Count)];
            switch (random.Next(3))
            {
                case 0: h.Orchestrator.Show(id, random.Next(16)); break;
                case 1: h.Orchestrator.MoveToBackground(id); break;
                default: h.Orchestrator.RemoveFromSlot(random.Next(16)); break;
            }
            h.CheckInvariants();
        }
        for (int slot = 0; slot < 16; slot++) h.Orchestrator.Show(h.Ids[slot], slot);
        Check(h.Sessions.Counts() is { Active: 16, Visible: 16, Background: 0 } && h.Hosts.Created.Count == 16 &&
              h.Ids.Select((id, index) => ReferenceEquals(h.Orchestrator.HostOf(id), hosts[index])).All(same => same) &&
              hosts.All(host => !host.Closed && host.Visible),
            "400 random show/background/clear steps across 16 positions keep the same 16 browsers (none recreated); all 16 end visible.");
        for (int slot = 4; slot < 16; slot++) h.Orchestrator.RemoveFromSlot(slot);
        Check(h.Sessions.Counts() is { Active: 16, Visible: 4, Background: 12 } && hosts.Skip(4).All(host => !host.Visible && !host.Closed),
            "Shrinking from 16 visible to 4 visible moves 12 sessions to the background without stopping them.");
        await h.ShutdownAndVerifyAsync(quiet: true);
    }

    static async Task TestCaptureKeepsProductionSchemaAsync(string root)
    {
        Fixture f = CreateFixture(root, SessionCapacity.SyntheticForDiagnostics(16));
        f.Activation.StartConcurrency = 4;
        Check((await f.Activation.ActivateAsync(f.Arrangement(16), CancellationToken.None)).Succeeded, "Sixteen synthetic sessions run.");
        for (int position = 1; position <= 16; position++)
            f.Workspace.Show(f.Accounts[position - 1].ProfileId, position);
        SessionArrangement captured = f.Activation.Capture(LayoutMode.Quad, 1, 1, 2, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 1);
        Check(captured.IsValid() && captured.Sessions.Count == 16 &&
              captured.Sessions.Count(item => item.Position is not null) == 4 && captured.Sessions.All(item => item.Position is null or <= 4),
            "Without a grid, 16 positioned sessions are saved in schema 1: positions 1-4 visible, positions 5-16 as background sessions.");
        SessionArrangement gridCapture = f.Activation.Capture(LayoutMode.Quad, 7, 1, 2, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 1,
            grid: new ArrangementGrid(4, 4));
        Check(gridCapture.IsValid() && gridCapture.SchemaVersion == 2 && gridCapture.Grid == new ArrangementGrid(4, 4) &&
              gridCapture.Layout == LayoutMode.Quad && gridCapture.SelectedPosition == 7 &&
              Enumerable.Range(1, 16).All(position => gridCapture.Sessions.Single(item => item.ProfileId == f.Accounts[position - 1].ProfileId).Position == position),
            "A 4 × 4 grid is captured with all 16 positions, the grid shape and the selected position (schema 2).");
        Check(f.Activation.StartConcurrency == 4 && new ArrangementActivation<FakeEnvironment>(f.Workspace, f.Library).StartConcurrency == 1,
            "The planner starts one browser at a time unless a caller opts in (production never does).");
        bool refused = false;
        try { f.Activation.StartConcurrency = 0; } catch (ArgumentOutOfRangeException) { refused = true; }
        Check(refused, "A start concurrency below 1 is refused.");
        await f.ShutdownAsync();
    }

    static async Task TestSixteenSessionRestorationAndMissingProfilesAsync(string root)
    {
        Fixture f = CreateFixture(Path.Combine(root, "sessions"), SessionCapacity.SyntheticForDiagnostics(16));
        SessionArrangement sixteen = f.Arrangement(16);
        string catalogRoot = Path.Combine(root, "catalog");
        var catalog = new ArrangementCatalog(catalogRoot);
        SavedWorkspace saved = catalog.Create("Sixteen", sixteen);
        var restoration = new StartupRestoration(catalog);
        restoration.Load();
        restoration.Configure(StartupMode.RestoreLast, null);
        restoration.Checkpoint(sixteen);

        static bool Same(SessionArrangement? left, SessionArrangement right) =>
            left is not null && left.IsValid() && left.Sessions.SequenceEqual(right.Sessions) && left.Layout == right.Layout;
        StartupRequest last = new StartupRestoration(new ArrangementCatalog(catalogRoot)).Load();
        Check(last.Disposition == StartupDisposition.Activate && Same(last.Arrangement, sixteen),
            "Restore last: a 16-session arrangement is persisted and read back unchanged in the production schema.");
        var reopened = new StartupRestoration(new ArrangementCatalog(catalogRoot));
        reopened.Load();
        reopened.Configure(StartupMode.OpenWorkspace, saved.Id);
        StartupRequest workspace = new StartupRestoration(new ArrangementCatalog(catalogRoot)).Load();
        Check(workspace.Disposition == StartupDisposition.Activate && Same(workspace.Arrangement, sixteen),
            "Open workspace at startup: the saved 16-session workspace is read back unchanged.");
        var interrupted = new StartupRestoration(new ArrangementCatalog(catalogRoot));
        interrupted.Load();
        interrupted.Begin(sixteen);
        StartupRequest retry = new StartupRestoration(new ArrangementCatalog(catalogRoot)).Load();
        Check(retry.Disposition == StartupDisposition.ManualRetry && Same(retry.Arrangement, sixteen),
            "An interrupted 16-session restoration is offered as a manual retry, never restarted automatically.");

        // The restored arrangement at production entitlements: a conflict, nothing starts.
        foreach ((SessionCapacity capacity, string label) in new[]
                 { (SessionCapacity.FromEntitlement(1), "FREE"), (SessionCapacity.FromEntitlement(4), "PRO") })
        {
            Fixture p = CreateFixture(Path.Combine(root, label), capacity, slots: 4);
            SessionArrangement restored = p.Arrangement(16);
            ActivationResult refused = await p.Activation.ActivateAsync(restored, CancellationToken.None);
            Check(!refused.Succeeded && refused.Problems.Any(problem => problem.Issue == ActivationIssue.Capacity) &&
                  p.Sessions.ActiveCount == 0 && p.Hosts.Created.Count == 0,
                $"{label}: restoring a 16-session arrangement reports the capacity conflict and starts nothing.");
            await p.ShutdownAsync();
        }

        // Missing profiles: two accounts were removed from the library after the workspace was saved.
        f.Activation.StartConcurrency = 4;
        string[] removed = [f.Accounts[5].ProfileId, f.Accounts[10].ProfileId];
        foreach (string id in removed) f.Library.RemoveProfile(id, _ => false);
        ActivationPlan plan = f.Activation.Plan(sixteen);
        Check(plan.CanApply && plan.Start.Count == 14 && plan.RequiredCapacity == 14 &&
              plan.Problems.Count(problem => problem.Issue == ActivationIssue.MissingProfile) == 2 &&
              removed.All(id => plan.Problems.Any(problem => problem.ProfileId == id)),
            "A 16-session workspace with two removed accounts plans 14 starts and names both missing accounts.");
        ActivationResult partial = await f.Activation.ActivateAsync(sixteen, CancellationToken.None, plan);
        Check(!partial.Succeeded && !partial.Cancelled && f.Sessions.Counts() is { Running: 14, Active: 14 } &&
              f.Hosts.Created.Count == 14 && removed.All(id => f.Sessions.Find(id) is null) &&
              f.Hosts.Created.All(host => !host.Closed),
            "Activation starts the 14 remaining accounts, reports the 2 missing ones and stops nothing.");
        await f.ShutdownAsync();
    }

    // ---------------------------------------------------------------- high-capacity persistence (schema 2)

    static SessionArrangement GridArrangement(Fixture f, ArrangementGrid grid, int positioned, int selected = 1) =>
        new(LayoutMode.Quad, selected, 1, 2, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 1,
            f.Accounts.Select((account, index) => account with { Position = index < positioned ? index + 1 : null }).ToArray(), null, grid);

    static async Task TestGridWorkspacePersistenceAsync(string root)
    {
        var sixteen = new ArrangementGrid(4, 4);
        // Save a running 16-position grid, read it back from disk and restore it into a fresh window.
        Fixture f = CreateFixture(Path.Combine(root, "first"), SessionCapacity.SyntheticForDiagnostics(16));
        f.Activation.StartConcurrency = 4;
        Check((await f.Activation.ActivateAsync(f.Arrangement(16), CancellationToken.None)).Succeeded, "Sixteen synthetic sessions run for the grid save.");
        int[] order = [16, 3, 9, 1, 12, 5, 7, 14, 2, 10, 4, 15, 8, 11, 6, 13]; // deliberately not the start order
        for (int position = 1; position <= 16; position++) f.Workspace.Show(f.Accounts[order[position - 1] - 1].ProfileId, position);
        SessionArrangement captured = f.Activation.Capture(LayoutMode.Quad, 11, 1, 2, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 1, grid: sixteen);
        string catalogRoot = Path.Combine(root, "catalog");
        SavedWorkspace saved = new ArrangementCatalog(catalogRoot).Create("Sixteen grid", captured);
        ArrangementRead<WorkspaceList> read = new ArrangementCatalog(catalogRoot).Workspaces;
        SessionArrangement reloaded = read.Value.Items.Single(item => item.Id == saved.Id).Arrangement;
        using (JsonDocument file = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(catalogRoot, "workspaces.json"))))
            Check(read.Status == ArrangementReadStatus.Loaded && file.RootElement.GetProperty("schemaVersion").GetInt32() == 2 &&
                  reloaded.Grid == sixteen && reloaded.SelectedPosition == 11 && reloaded.Sessions.SequenceEqual(captured.Sessions),
                "A 16-position grid workspace is written as schema 2 and read back with every profile ID, position and the grid shape.");

        Fixture g = CreateFixture(Path.Combine(root, "restore"), SessionCapacity.SyntheticForDiagnostics(16));
        g.Activation.StartConcurrency = 4;
        // The restoring window uses the same synthetic profile IDs (stable IDs are what a workspace stores).
        SessionArrangement mapped = reloaded with
        {
            Sessions = reloaded.Sessions.Select(item => item with
            {
                ProfileId = g.Accounts[f.Accounts.ToList().FindIndex(a => a.ProfileId == item.ProfileId)].ProfileId,
                GameId = g.Accounts[f.Accounts.ToList().FindIndex(a => a.ProfileId == item.ProfileId)].GameId
            }).ToArray()
        };
        ActivationResult restored = await g.Activation.ActivateAsync(mapped, CancellationToken.None);
        Check(restored.Succeeded && restored.Plan.Start.Count == 16 && g.Hosts.Created.Count == 16 &&
              mapped.Sessions.All(item => g.Workspace.ProfileAt(item.Position!.Value) == item.ProfileId),
            "Restoring the saved 16-position grid into a new window starts 16 browsers and places each profile in its saved cell.");
        foreach (ArrangementSession item in mapped.Sessions.Take(8)) g.Workspace.MoveToBackground(item.ProfileId);
        g.Workspace.Show(mapped.Sessions[15].ProfileId, 1);
        ActivationResult reused = await g.Activation.ActivateAsync(mapped, CancellationToken.None);
        Check(reused.Succeeded && reused.Plan.Reuse.Count == 16 && reused.Plan.Start.Count == 0 && g.Hosts.Created.Count == 16 &&
              g.Hosts.Created.All(host => !host.Closed) && mapped.Sessions.All(item => g.Workspace.ProfileAt(item.Position!.Value) == item.ProfileId),
            "Re-opening it after the cells were rearranged reuses all 16 running browsers and restores every cell.");
        SessionArrangement fifteen = mapped with { Sessions = mapped.Sessions.Where(item => item.Position != 16).ToArray() };
        string outsider = mapped.Sessions.Single(item => item.Position == 16).ProfileId;
        ActivationResult partial = await g.Activation.ActivateAsync(fifteen, CancellationToken.None);
        Check(partial.Succeeded && partial.Plan.Outside.SequenceEqual([outsider]) && g.Sessions.GetStatus(outsider) == ProfileSessionStatus.Running &&
              g.Workspace.PositionOf(outsider) is null && g.Sessions.ActiveCount == 16 && g.Hosts.Created.All(host => !host.Closed),
            "A 15-position grid opened over 16 running sessions keeps the unrelated session running in the background.");

        // Restoration: the last arrangement may be a grid (schema 2 restoration file).
        string restorationRoot = Path.Combine(root, "restoration");
        var restoration = new StartupRestoration(new ArrangementCatalog(restorationRoot));
        restoration.Load();
        restoration.Configure(StartupMode.RestoreLast, null);
        restoration.Checkpoint(captured);
        StartupRequest last = new StartupRestoration(new ArrangementCatalog(restorationRoot)).Load();
        Check(last.Disposition == StartupDisposition.Activate && last.Arrangement?.Grid == sixteen &&
              last.Arrangement.Sessions.SequenceEqual(captured.Sessions),
            "Restore last keeps a 16-position grid arrangement across restarts.");

        // Production entitlements and windows: a grid is refused, nothing starts, nothing is bypassed.
        foreach ((SessionCapacity capacity, int slots, string label) in new[]
                 { (SessionCapacity.FromEntitlement(1), 4, "FREE"), (SessionCapacity.FromEntitlement(4), 4, "PRO"),
                   (SessionCapacity.SyntheticForDiagnostics(8), 8, "experimental 8") })
        {
            Fixture p = CreateFixture(Path.Combine(root, label.Replace(' ', '-')), capacity, slots: slots);
            foreach ((ArrangementGrid shape, int positioned) in new[] { (sixteen, 16), (new ArrangementGrid(3, 2), 4) })
            {
                if (shape.Cells <= Math.Min(slots, capacity.MaxSessions)) continue;
                SessionArrangement grid = GridArrangement(p, shape, positioned);
                ActivationPlan plan = p.Activation.Plan(grid);
                ActivationResult refused = await p.Activation.ActivateAsync(grid, CancellationToken.None);
                Check(!plan.CanApply && plan.Problems.Any(problem => problem.Issue == ActivationIssue.Position) &&
                      !refused.Succeeded && p.Sessions.ActiveCount == 0 && p.Hosts.Created.Count == 0,
                    $"{label}: a {shape.Columns} × {shape.Rows} grid workspace ({positioned} positioned) is refused as an unavailable position and starts nothing.");
            }
            await p.ShutdownAsync();
        }
        await f.ShutdownAsync();
        await g.ShutdownAsync();
    }

    static void TestGridArrangementValidation()
    {
        ArrangementSession[] sessions = [new("p-one", "g-one", 1), new("p-two", "g-one", 6)];
        SessionArrangement six = new(LayoutMode.Quad, 6, 1, 2, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 1, sessions, null,
            new ArrangementGrid(3, 2));
        Check(six.IsValid() && six.SchemaVersion == 2, "A 3 × 2 grid with positions 1 and 6 is a valid schema-2 arrangement.");
        Check(!(six with { Grid = null }).IsValid(), "Without its grid the same arrangement is invalid (position 6 needs a grid).");
        Check(!(six with { Sessions = [new("p-one", "g-one", 7)] }).IsValid() && !(six with { SelectedPosition = 7 }).IsValid(),
            "A position or selection beyond the grid's cells is invalid.");
        Check(new[] { new ArrangementGrid(5, 5), new ArrangementGrid(2, 1), new ArrangementGrid(4, 1), new ArrangementGrid(0, 0), new ArrangementGrid(-4, -4) }
                  .All(shape => !(six with { Grid = shape }).IsValid()),
            "Unsupported grid shapes are invalid.");
        Check(!(six with { Layout = LayoutMode.Solo }).IsValid(), "A grid must be carried by the QUAD layout (its schema-1 fallback).");
        Check(ArrangementGrid.Shapes.Select(shape => shape.Cells).SequenceEqual([6, 8, 9, 12, 16]),
            "Exactly the SIX, EIGHT, NINE, TWELVE and SIXTEEN shapes can be saved.");
    }

    static string Document(string name, int schema, string content) =>
        $"{{\"format\":\"driftr-{name}\",\"schemaVersion\":{schema},\"sha256\":\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))}\",\"content\":{content}}}";

    static void TestArrangementSchemaVersioning(string root)
    {
        // Schema 1 stays byte-for-byte schema 1: no grid key, version 1.
        string v1Root = Path.Combine(root, "v1");
        var catalog = new ArrangementCatalog(v1Root);
        SessionArrangement quad = new(LayoutMode.Quad, 1, 1, 2, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 1,
            [new("p-one", "g-one", 1), new("p-two", "g-one", null)]);
        catalog.Create("Quad", quad);
        string v1 = File.ReadAllText(Path.Combine(v1Root, "workspaces.json"));
        Check(v1.Contains("\"schemaVersion\":1", StringComparison.Ordinal) && !v1.Contains("grid", StringComparison.OrdinalIgnoreCase) &&
              !v1.Contains("schemaVersion\":2", StringComparison.Ordinal),
            "A workspace list without grids is still written as schema 1 with no grid field.");
        SessionArrangement six = quad with { Sessions = [new("p-one", "g-one", 1), new("p-two", "g-one", 6)], Grid = new ArrangementGrid(3, 2) };
        SavedWorkspace grid = catalog.Create("Six", six);
        Check(File.ReadAllText(Path.Combine(v1Root, "workspaces.json")).Contains("\"schemaVersion\":2", StringComparison.Ordinal) &&
              catalog.Workspaces.Value.Items.Count == 2,
            "Adding a grid workspace raises the list to schema 2 and keeps the schema-1 workspace.");
        catalog.Delete(grid);
        Check(File.ReadAllText(Path.Combine(v1Root, "workspaces.json")).Contains("\"schemaVersion\":1", StringComparison.Ordinal),
            "Removing the last grid workspace writes schema 1 again.");

        // A pre-Phase-4D reader (schema 1 only) treats a schema-2 file as a future version: read-only, untouched.
        catalog.Create("Six again", six);
        string path = Path.Combine(v1Root, "workspaces.json");
        byte[] before = File.ReadAllBytes(path);
        var legacyReader = new ArrangementStore<WorkspaceList>(v1Root, "workspaces", WorkspaceList.Empty, value => value.IsValid());
        bool readOnly = false;
        try { legacyReader.Update(list => new(list.Items.Take(1).ToArray())); } catch (ArrangementReadOnlyException) { readOnly = true; }
        Check(legacyReader.Read().Status == ArrangementReadStatus.Future && readOnly && File.ReadAllBytes(path).SequenceEqual(before),
            "A schema-1 reader treats the schema-2 file as a future version and never overwrites it.");

        // Future schema (3) and mislabeled or unsupported content.
        string WorkspaceContent(string arrangementJson) =>
            $"{{\"items\":[{{\"id\":\"w-one\",\"name\":\"Grid\",\"arrangement\":{arrangementJson},\"createdUtc\":\"2026-01-01T00:00:00+00:00\",\"modifiedUtc\":\"2026-01-01T00:00:00+00:00\"}}]}}";
        string Arrangement(string grid, string layout = "Quad", int position = 6) =>
            $"{{\"layout\":\"{layout}\",\"selectedPosition\":1,\"duoFirst\":1,\"duoSecond\":2,\"duoOrientation\":\"Horizontal\",\"threeLayout\":\"ThreeLargeLeft\",\"threeLargePosition\":1,\"sessions\":[{{\"profileId\":\"p-one\",\"gameId\":\"g-one\",\"position\":{position}}}],\"threeOmittedPosition\":null{grid}}}";
        (string Label, int Schema, string Content, ArrangementReadStatus Expected)[] cases =
        [
            ("schema 2 with a 3 × 2 grid", 2, WorkspaceContent(Arrangement(",\"grid\":{\"columns\":3,\"rows\":2}")), ArrangementReadStatus.Loaded),
            ("schema 3", 3, WorkspaceContent(Arrangement(",\"grid\":{\"columns\":3,\"rows\":2}")), ArrangementReadStatus.Future),
            ("a grid labelled schema 1", 1, WorkspaceContent(Arrangement(",\"grid\":{\"columns\":3,\"rows\":2}")), ArrangementReadStatus.Damaged),
            ("an unsupported 5 × 5 grid", 2, WorkspaceContent(Arrangement(",\"grid\":{\"columns\":5,\"rows\":5}")), ArrangementReadStatus.Damaged),
            ("a grid on the SOLO layout", 2, WorkspaceContent(Arrangement(",\"grid\":{\"columns\":3,\"rows\":2}", "Solo")), ArrangementReadStatus.Damaged),
            ("position 7 in a 3 × 2 grid", 2, WorkspaceContent(Arrangement(",\"grid\":{\"columns\":3,\"rows\":2}", position: 7)), ArrangementReadStatus.Damaged),
            ("position 6 without a grid", 1, WorkspaceContent(Arrangement("")), ArrangementReadStatus.Damaged),
        ];
        foreach ((string label, int schema, string content, ArrangementReadStatus expected) in cases)
        {
            string caseRoot = Path.Combine(root, "case-" + Array.FindIndex(cases, item => item.Label == label));
            Directory.CreateDirectory(caseRoot);
            string file = Path.Combine(caseRoot, "workspaces.json");
            File.WriteAllText(file, Document("workspaces", schema, content));
            byte[] original = File.ReadAllBytes(file);
            var store = new ArrangementCatalog(caseRoot);
            ArrangementRead<WorkspaceList> result = store.Workspaces;
            bool locked = false;
            if (expected != ArrangementReadStatus.Loaded)
                try { store.Create("New", quad); } catch (ArrangementReadOnlyException) { locked = true; }
            Check(result.Status == expected && (expected == ArrangementReadStatus.Loaded || (locked && result.Value.Items.Count == 0)) &&
                  File.ReadAllBytes(file).SequenceEqual(original),
                $"Workspaces file with {label}: {expected}{(expected == ArrangementReadStatus.Loaded ? "" : ", read-only and left untouched")}.");
        }
    }

    // ---------------------------------------------------------------- favorites persistence

    static void TestPersistedDuplicateFavorites(string root)
    {
        const string duplicates = "{\"items\":[{\"kind\":\"Profile\",\"id\":\"p-one\"},{\"kind\":\"Game\",\"id\":\"g-one\"},{\"kind\":\"Profile\",\"id\":\"p-one\"}]}";
        const string good = "{\"items\":[{\"kind\":\"Game\",\"id\":\"g-one\"}]}";

        // No backup: the duplicated file is damaged, read-only and never rewritten.
        string alone = Path.Combine(root, "no-backup");
        Directory.CreateDirectory(alone);
        string file = Path.Combine(alone, "favorites.json");
        File.WriteAllText(file, Document("favorites", 1, duplicates));
        byte[] original = File.ReadAllBytes(file);
        var catalog = new ArrangementCatalog(alone);
        ArrangementRead<FavoriteList> read = catalog.Favorites;
        bool readOnly = false;
        try { catalog.AddFavorite(new(FavoriteKind.Game, "g-two")); } catch (ArrangementReadOnlyException) { readOnly = true; }
        Check(read.Status == ArrangementReadStatus.Damaged && read.Value.Items.Count == 0 && readOnly &&
              File.ReadAllBytes(file).SequenceEqual(original) && Directory.GetFiles(alone, "favorites.json.damaged-*").Length == 0,
            "Persisted favorites with a duplicate reference are rejected as damaged; with no backup they are read-only and left untouched.");

        // With a backup: the last good list is recovered; the first write keeps the damaged bytes beside it.
        string backed = Path.Combine(root, "backup");
        Directory.CreateDirectory(backed);
        file = Path.Combine(backed, "favorites.json");
        File.WriteAllText(file, Document("favorites", 1, duplicates));
        File.WriteAllText(file + ".bak", Document("favorites", 1, good));
        original = File.ReadAllBytes(file);
        catalog = new ArrangementCatalog(backed);
        read = catalog.Favorites;
        Check(read.Status == ArrangementReadStatus.Recovered && read.Value.Items.SequenceEqual([new Favorite(FavoriteKind.Game, "g-one")]),
            "Duplicated favorites recover the last good list from the backup.");
        catalog.AddFavorite(new(FavoriteKind.Profile, "p-two"));
        string[] kept = Directory.GetFiles(backed, "favorites.json.damaged-*");
        Check(kept.Length == 1 && File.ReadAllBytes(kept[0]).SequenceEqual(original) &&
              catalog.Favorites.Value.Items.SequenceEqual([new Favorite(FavoriteKind.Game, "g-one"), new Favorite(FavoriteKind.Profile, "p-two")]),
            "The first change after recovery preserves the damaged file's exact bytes beside the new list.");
    }

    // ---------------------------------------------------------------- build isolation

    static Assembly Product => typeof(SessionManager).Assembly;

    static readonly string[] ExperimentalTypes =
        ["PokeQuad.Sessions.ExperimentalCapacityFixture", "PokeQuad.Sessions.ExperimentalCapacity"];

    static bool ContainsUtf16(byte[] bytes, string value)
    {
        byte[] needle = Encoding.Unicode.GetBytes(value);
        return bytes.AsSpan().IndexOf(needle) >= 0;
    }

#if DRIFTR_EXPERIMENTAL_CAPACITY
    static void TestExperimentalBuildContainsFixture()
    {
        Check(ExperimentalTypes.All(name => Product.GetType(name) is not null),
            "The development-only capacity build contains the experimental fixture, grids and texts.");
    }

    static void TestFixtureFailsClosed(string root)
    {
        string data = Path.Combine(root, "Data");
        string legacy = Path.Combine(root, "Legacy");
        string realLocal = Path.Combine(root, "LocalAppData");
        string[] real = [Path.Combine(realLocal, "DRIFTR"), Path.Combine(realLocal, "RyVex")];
        ExperimentalCapacityContext valid = new(true, true, false, "http://127.0.0.1:43123/", data, legacy, data, legacy, real);
        Check(ExperimentalCapacityFixture.Resolve(null, valid) is null, "Without the development variable the fixture is inert.");
        foreach (int capacity in new[] { 4, 8, 12, 16 })
        {
            ExperimentalCapacity resolved = ExperimentalCapacityFixture.Resolve(capacity.ToString(), valid)!;
            Check(resolved.Sessions == capacity && resolved.Capacity is { IsSynthetic: true } && resolved.Capacity.MaxSessions == capacity &&
                  resolved.PositionCount == capacity && resolved.Grids.All(grid => (int)grid <= capacity),
                $"A valid isolated configuration grants exactly {capacity} synthetic sessions and {capacity} positions.");
        }
        foreach (string bad in new[] { "", "0", "1", "2", "5", "17", "32", "64", "-16", "+16", "016", "16.0", "1e1", "sixteen", "16;4", "0x10" })
            Check(Refused(() => ExperimentalCapacityFixture.Resolve(bad, valid)), $"Capacity value '{bad}' is refused.");
        Check(Refused(() => ExperimentalCapacityFixture.Resolve("16", valid with { IsRuntimeProbe = false })), "A non-probe process is refused.");
        Check(Refused(() => ExperimentalCapacityFixture.Resolve("16", valid with { GuardActive = false })), "An inactive network guard is refused.");
        Check(Refused(() => ExperimentalCapacityFixture.Resolve("16", valid with { LiveLicensing = true })), "Live licensing is refused.");
        foreach (string? home in new string?[] { null, "", PokeQuad.Config.AppConfig.DefaultUrl, "https://127.0.0.1:43123/", "http://localhost:43123/",
                     "http://127.0.0.1/", "http://user@127.0.0.1:43123/", "file:///C:/fixture.html", "http://192.168.1.10:43123/" })
            Check(Refused(() => ExperimentalCapacityFixture.Resolve("16", valid with { HomeUrl = home })), $"Home page '{home}' is refused.");
        Check(Refused(() => ExperimentalCapacityFixture.Resolve("16", valid with { ConfiguredDataRoot = null })) &&
              Refused(() => ExperimentalCapacityFixture.Resolve("16", valid with { ConfiguredLegacyRoot = " " })),
            "Missing explicit synthetic data folders are refused.");
        Check(Refused(() => ExperimentalCapacityFixture.Resolve("16", valid with { DataDirectory = real[0] })) &&
              Refused(() => ExperimentalCapacityFixture.Resolve("16", valid with { DataDirectory = Path.Combine(real[0], "Profiles") })) &&
              Refused(() => ExperimentalCapacityFixture.Resolve("16", valid with { LegacyDataDirectory = real[1] })) &&
              Refused(() => ExperimentalCapacityFixture.Resolve("16", valid with { DataDirectory = realLocal })),
            "A real DRIFTR or RyVex folder, a folder inside one or a folder containing one is refused.");
    }

    static bool Refused(Func<object?> action)
    {
        try { action(); return false; }
        catch (TestIsolationException) { return true; }
    }

    static void TestSessionGridPlacements()
    {
        foreach (SessionGrid grid in Enum.GetValues<SessionGrid>())
        {
            (int columns, int rows) = SessionGridLayout.Shape(grid);
            IReadOnlyList<PanelPlacement> placements = SessionGridLayout.Placements(grid, 16);
            PanelPlacement[] visible = placements.Where(placement => placement.Visible).ToArray();
            Check(columns * rows == (int)grid && placements.Count == 16 && visible.Length == (int)grid &&
                  visible.Select(placement => (placement.Row, placement.Column)).Distinct().Count() == visible.Length &&
                  visible.All(placement => placement.Row < rows && placement.Column < columns && placement.RowSpan == 1 && placement.ColumnSpan == 1) &&
                  placements.Skip((int)grid).All(placement => !placement.Visible),
                $"{grid} is a {columns} × {rows} grid of distinct cells; positions beyond it stay hidden.");
            Check(Throws(() => SessionGridLayout.Placements(grid, (int)grid - 1)) && Throws(() => SessionGridLayout.Placements(grid, 17)),
                $"{grid} refuses a position count that cannot hold it.");
        }
        foreach (string key in PokeQuad.CapacityText.Keys)
        {
            string english = PokeQuad.CapacityText.Get(key, PokeQuad.Presentation.UiLanguage.English);
            string portuguese = PokeQuad.CapacityText.Get(key, PokeQuad.Presentation.UiLanguage.Portuguese);
            Check(english.Length > 0 && portuguese.Length > 0 &&
                  System.Text.RegularExpressions.Regex.Matches(english, @"\{\d\}").Select(match => match.Value).Order()
                      .SequenceEqual(System.Text.RegularExpressions.Regex.Matches(portuguese, @"\{\d\}").Select(match => match.Value).Order()),
                $"Experimental text '{key}' exists in English and Brazilian Portuguese with the same placeholders.");
        }
        Check(Enum.GetValues<SessionGrid>().All(grid =>
                  SessionGridLayout.ToArrangement(grid) is { } saved && saved.IsValid() && saved.Cells == (int)grid &&
                  SessionGridLayout.FromArrangement(saved) == grid),
            "Every experimental grid maps to a valid saved shape with the same cell count and back.");
        Check(SessionGridLayout.FromArrangement(new PokeQuad.Workspaces.ArrangementGrid(5, 5)) is null,
            "A saved shape the build does not offer maps to no grid.");
    }

    static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (ArgumentOutOfRangeException) { return true; }
    }
#else
    static void TestProductionBuildExcludesFixture()
    {
        Check(ExperimentalTypes.All(name => Product.GetType(name) is null),
            "The production build contains no synthetic capacity types.");
        Type window = Product.GetType("PokeQuad.MainWindow")!;
        string[] members = ["ApplyExperimentalCapacityForProbe", "ExperimentalCapacity", "HandleShortcutForProbe",
            "SelectedPositionForProbe", "GoToPositionMenuOpenForProbe", "CloseGoToPositionMenuForProbe"];
        Check(members.All(name => window.GetMember(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Length == 0),
            "The production main window has no synthetic capacity entry point.");
        byte[] image = File.ReadAllBytes(Product.Location);
        Check(!ContainsUtf16(image, "DRIFTR_EXPERIMENTAL_CAPACITY") && !ContainsUtf16(image, "EXPERIMENTAL ·"),
            "The production DRIFTR.dll does not contain the development variable name or the experimental badge text.");
        Check(ContainsUtf16(image, "Go to position") && ContainsUtf16(image, "Ir para a posição"),
            "The production DRIFTR.dll includes authenticated grid keyboard navigation.");
        Check(Product.GetCustomAttributes<AssemblyMetadataAttribute>().All(attribute => !attribute.Key.Contains("Experimental", StringComparison.OrdinalIgnoreCase)),
            "The production assembly carries no experimental metadata.");
    }
#endif

    static void TestPublishProfilesNeverEnableExperimentalCapacity()
    {
        string root = SourceRoot();
        string[] profiles = Directory.GetFiles(Path.Combine(root, "Properties", "PublishProfiles"), "*.pubxml");
        Check(profiles.Length > 0 && profiles.All(path => !File.ReadAllText(path).Contains("DriftrExperimentalCapacity", StringComparison.OrdinalIgnoreCase) &&
                                                          !File.ReadAllText(path).Contains("DRIFTR_EXPERIMENTAL_CAPACITY", StringComparison.Ordinal)),
            $"None of the {profiles.Length} publish profiles enables the experimental capacity build.");
        string project = File.ReadAllText(Path.Combine(root, "PokeQuad.csproj"));
        int define = project.IndexOf("DRIFTR_EXPERIMENTAL_CAPACITY</DefineConstants>", StringComparison.Ordinal);
        int condition = project.LastIndexOf("<PropertyGroup Condition=\"'$(DriftrExperimentalCapacity)' == 'true'\">", define, StringComparison.Ordinal);
        Check(define > 0 && condition > 0 && project.IndexOf("</PropertyGroup>", condition, StringComparison.Ordinal) > define &&
              project.Split("DRIFTR_EXPERIMENTAL_CAPACITY</DefineConstants>").Length == 2,
            "PokeQuad.csproj defines DRIFTR_EXPERIMENTAL_CAPACITY only inside the opt-in DriftrExperimentalCapacity group.");
        foreach (string file in Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
                     .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "Runs" or "Tests" or "RuntimeProbe")))
        {
            string source = File.ReadAllText(file);
            if (!source.Contains("ExperimentalCapacityFixture", StringComparison.Ordinal)) continue;
            Check(source.TrimStart('\uFEFF').StartsWith("#if DRIFTR_EXPERIMENTAL_CAPACITY", StringComparison.Ordinal) &&
                  source.TrimEnd().EndsWith("#endif", StringComparison.Ordinal),
                $"{Path.GetFileName(file)} uses the experimental fixture only inside #if DRIFTR_EXPERIMENTAL_CAPACITY.");
        }
    }

    static string SourceRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "PokeQuad.csproj"))) return directory.FullName;
        throw new InvalidOperationException("FAIL: the source root (PokeQuad.csproj) was not found.");
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        _checks++;
        Console.WriteLine("PASS: " + message);
    }
}
