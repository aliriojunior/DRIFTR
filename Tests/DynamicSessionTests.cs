using System.Collections.Concurrent;
using PokeQuad.Resources;
using PokeQuad.Sessions;

/// <summary>
/// DRIFTR 2.0 Phase 2: dynamic session orchestration, resource sampling and the memory-budget policy.
/// Everything runs on one dedicated "UI" thread (a single-threaded synchronization context), so UI-thread
/// affinity is enforced for real. Browsers, environments and processes are fakes; every folder is synthetic
/// and under the test root. No WebView2, no real profile, no network.
/// </summary>
static class DynamicSessionTests
{
    public static Task RunAsync(string root)
    {
        SingleThreadContext.Run(() => RunCoreAsync(root));
        return Task.CompletedTask;
    }

    static async Task RunCoreAsync(string root)
    {
        TestCapacityNeverExceedsEntitlement();
        await TestConcurrentStartsCannotBypassTheLimitAsync(Path.Combine(root, "concurrent"));
        await TestBackgroundSessionsCountTowardTheLimitAsync(Path.Combine(root, "background-limit"));
        await TestDuplicatesAreRejectedWithoutSideEffectsAsync(Path.Combine(root, "duplicates"));
        await TestFailedStartReleasesCapacityAndCanRetryAsync(Path.Combine(root, "failed-start"));
        await TestStopDuringStartCancelsAndReleasesAsync(Path.Combine(root, "stop-during-start"));
        await TestStopWaitsForBrowserExitAndKeepsProfileDataAsync(Path.Combine(root, "stop"));
        await TestSleepIsExplicitAndHoldsNoCapacityAsync(Path.Combine(root, "sleep"));
        await TestFaultedSessionRetryAndRecoveryAsync(Path.Combine(root, "fault"));
        await TestPresentationNeverStartsOrStopsSessionsAsync(Path.Combine(root, "presentation"));
        await TestResizeAndRemoveFromSlotKeepSessionsAsync(Path.Combine(root, "resize"));
        await TestDowngradeIsDeterministicAndStopsNothingAsync(Path.Combine(root, "downgrade"));
        await TestFailuresDoNotAffectOtherProfilesAsync(Path.Combine(root, "isolation"));
        await TestSharedEnvironmentStopWaitsOnlyForTheLastSessionAsync(Path.Combine(root, "shared"));
        await TestShutdownCleansUpEverythingAsync(Path.Combine(root, "shutdown"));
        await TestExitWaitTimeoutIsReportedAsync(Path.Combine(root, "exit-timeout"));
        await TestOrchestratorIsUiThreadAffineAsync(Path.Combine(root, "ui-thread"));
        await TestSyntheticSixteenSessionsAsync(Path.Combine(root, "synthetic-16"));
        await TestRandomisedInterleavingsKeepInvariantsAsync(Path.Combine(root, "random"));
        TestProfileCatalogFormat(Path.Combine(root, "catalog"));
        TestSamplerCountsEachProcessOnce();
        TestSamplerCpuDeltasAndPidReuse();
        TestSamplerContainsFailures();
        TestPressureClassification();
        TestBudgetPresets();
        TestBudgetHysteresisDwellAndCooldown();
        TestBudgetPressureAndRecommendations();
        TestBudgetPolicyIsPureAdvice();
    }

    // ---------------------------------------------------------------- sessions

    static void TestCapacityNeverExceedsEntitlement()
    {
        Assert(SessionCapacity.FromEntitlement(1).MaxSessions == 1 && SessionCapacity.FromEntitlement(0).MaxSessions == 1,
            "FREE (and any unknown low value) keeps one session.");
        Assert(SessionCapacity.FromEntitlement(4).MaxSessions == 4 && !SessionCapacity.FromEntitlement(4).IsSynthetic,
            "PRO and lifetime keep four sessions.");
        Assert(SessionCapacity.FromEntitlement(16).MaxSessions == 4 && SessionCapacity.FromEntitlement(int.MaxValue).MaxSessions == 4,
            "A server value above four still yields four: there is no ULTRA entitlement.");
        Assert(SessionCapacity.SyntheticForDiagnostics(16) is { MaxSessions: 16, IsSynthetic: true },
            "Diagnostics may use a synthetic capacity, and it is marked synthetic.");
        AssertThrows<ArgumentOutOfRangeException>(() => SessionCapacity.SyntheticForDiagnostics(0));
        AssertThrows<ArgumentOutOfRangeException>(() => SessionCapacity.SyntheticForDiagnostics(SessionCapacity.SyntheticMaximum + 1));
        Assert(true, "Synthetic capacities are bounded (1-64).");
        Assert(!SessionCapacity.FromEntitlement(1).AllowsLegacySlot(2) && SessionCapacity.FromEntitlement(4).AllowsLegacySlot(4),
            "The 1.x FREE rule (Account 1 only) is unchanged.");
    }

    static async Task TestConcurrentStartsCannotBypassTheLimitAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 6);
        foreach (string id in h.Ids) h.Hosts.Gate(id);
        var starts = h.Ids.Select(id => h.Orchestrator.StartAsync(id)).ToArray();
        Assert(starts.Take(4).All(task => !task.IsCompleted) &&
               starts.Skip(4).All(task => task.IsCompleted && task.Result.Decision == SessionStartDecision.LimitReached),
            "Capacity is reserved synchronously: with four starts still initialising, the fifth and sixth are refused at once.");
        Assert(h.Hosts.Created.Count == 4 && h.Sessions.Counts() is { Active: 4, Starting: 4 },
            "Refused starts create no browser host and hold nothing.");
        foreach (string id in h.Ids.Take(4)) h.Hosts.Release(id);
        var results = await Task.WhenAll(starts.Take(4));
        Assert(results.All(result => result.Succeeded) && h.Sessions.Counts() is { Running: 4, Background: 4 } &&
               h.Pool.EnvironmentCount == 4,
            "The four reserved starts complete; each holds one environment.");
        Assert((await h.Orchestrator.StartAsync(h.Ids[4])).Decision == SessionStartDecision.LimitReached,
            "With four running, a fifth start is still refused.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestBackgroundSessionsCountTowardTheLimitAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 5);
        for (int i = 0; i < 4; i++) await h.Orchestrator.StartAsync(h.Ids[i]);
        Assert(h.Sessions.Counts() is { Visible: 0, Background: 4 } && h.Orchestrator.Slots.Assignments.All(slot => slot is null),
            "Sessions can run with nothing shown.");
        Assert((await h.Orchestrator.StartAsync(h.Ids[4], SessionPresence.Visible)).Decision == SessionStartDecision.LimitReached,
            "Background sessions count toward the limit, even when a visible slot is free.");
        await h.ShutdownAndVerifyAsync();

        var free = Harness.Create(root + "-free", SessionCapacity.FromEntitlement(1), syntheticProfiles: 2);
        Assert((await free.Orchestrator.StartAsync(free.Ids[0])).Succeeded &&
               (await free.Orchestrator.StartAsync(free.Ids[1])).Decision == SessionStartDecision.LimitReached,
            "FREE keeps exactly one session, background included.");
        await free.ShutdownAndVerifyAsync();
    }

    static async Task TestDuplicatesAreRejectedWithoutSideEffectsAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 2);
        string id = h.Ids[0];
        h.Hosts.Gate(id);
        Task<SessionOperationResult> first = h.Orchestrator.StartAsync(id);
        SessionOperationResult duplicate = await h.Orchestrator.StartAsync(id);
        Assert(duplicate.Decision == SessionStartDecision.AlreadyActive && h.Hosts.Created.Count == 1,
            "A second start of a starting profile is refused and creates no second browser.");
        h.Hosts.Release(id);
        await first;
        Assert((await h.Orchestrator.StartAsync(id)).Decision == SessionStartDecision.AlreadyActive && h.Pool.LeaseCount(h.Key(id)) == 1,
            "A running profile cannot be opened twice; the pool still holds one lease.");
        Assert((await h.Orchestrator.StartAsync("unknown")).Decision == SessionStartDecision.UnknownProfile,
            "Unknown profiles never start.");
        await AssertThrowsAsync<ArgumentOutOfRangeException>(() => h.Orchestrator.StartAsync(h.Ids[1], SessionPresence.Visible, 9));
        Assert(h.Sessions.ActiveCount == 1 && h.Hosts.Created.Count == 1,
            "An invalid slot is refused before any capacity or browser is taken.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestFailedStartReleasesCapacityAndCanRetryAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(1), syntheticProfiles: 2);
        string id = h.Ids[0];
        h.Hosts.FailNext(id);
        SessionOperationResult failed = await h.Orchestrator.StartAsync(id, SessionPresence.Visible);
        FakeHost host = h.Hosts.Last(id);
        Assert(failed.Outcome == SessionOperationOutcome.Failed && failed.Detail == "InvalidOperationException",
            "A browser start failure is reported with its type only.");
        Assert(h.Sessions.ActiveCount == 0 && h.Pool.EnvironmentCount == 0 && host.CleanedUp && host.Closed &&
               h.Orchestrator.Slots.SlotOf(id) is null,
            "A failed start releases capacity, the environment lease, the browser and any slot.");
        Assert(h.Sessions.GetStatus(id) == ProfileSessionStatus.Failed && h.Sessions.Counts().Failed == 1,
            "The failure is remembered for the profile (Failed status) until it runs again.");
        Assert((await h.Orchestrator.StartAsync(h.Ids[1])).Succeeded,
            "The released capacity is available to another profile at once.");
        await h.Orchestrator.StopAsync(h.Ids[1]);

        h.Factory.FailNext = true;
        SessionOperationResult environmentFailed = await h.Orchestrator.StartAsync(id);
        Assert(environmentFailed.Outcome == SessionOperationOutcome.Failed && h.Sessions.ActiveCount == 0 && h.Pool.EnvironmentCount == 0,
            "An environment creation failure is handled the same way.");
        h.Hosts.CreateThrows = true;
        SessionOperationResult hostFailed = await h.Orchestrator.StartAsync(id);
        h.Hosts.CreateThrows = false;
        Assert(hostFailed.Outcome == SessionOperationOutcome.Failed && hostFailed.Detail == "InvalidOperationException" &&
               h.Sessions.ActiveCount == 0 && h.Pool.EnvironmentCount == 0 && h.Sessions.GetStatus(id) == ProfileSessionStatus.Failed,
            "A failure to create the browser host releases the reservation (no capacity leak).");
        SessionOperationResult retried = await h.Orchestrator.RetryAsync(id, SessionPresence.Visible);
        Assert(retried.Succeeded && h.Sessions.GetStatus(id) == ProfileSessionStatus.Running && h.Sessions.LastFailure(id) is null &&
               h.Orchestrator.Slots.SlotOf(id) == 0,
            "Retry starts a failed profile again and clears its failure.");
        Assert((await h.Orchestrator.RetryAsync(id)).Outcome == SessionOperationOutcome.NotApplicable,
            "Retry does nothing to a healthy running session.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestStopDuringStartCancelsAndReleasesAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 2);
        string id = h.Ids[0];
        h.Hosts.Gate(id);
        Task<SessionOperationResult> start = h.Orchestrator.StartAsync(id, SessionPresence.Visible);
        Task<SessionOperationResult> stop = h.Orchestrator.StopAsync(id);
        Assert(!stop.IsCompleted && h.Sessions.IsActive(id), "A stop during startup waits for the start to unwind; capacity stays reserved meanwhile.");
        h.Hosts.Release(id);
        Assert((await start).Outcome == SessionOperationOutcome.Cancelled && (await stop).Outcome == SessionOperationOutcome.Cancelled,
            "The start reports Cancelled, not Failed.");
        FakeHost host = h.Hosts.Last(id);
        Assert(!h.Sessions.IsActive(id) && h.Pool.EnvironmentCount == 0 && host.Closed && !host.Visible &&
               h.Sessions.GetStatus(id) == ProfileSessionStatus.NotRunning && h.Orchestrator.Slots.SlotOf(id) is null,
            "A cancelled start releases everything and is not recorded as a failure.");

        h.Factory.HoldCreation = true;
        Task<SessionOperationResult> waitingForEnvironment = h.Orchestrator.StartAsync(h.Ids[1]);
        Task<SessionOperationResult> stopWhileCreating = h.Orchestrator.StopAsync(h.Ids[1], sleep: true);
        h.Factory.HoldCreation = false;
        h.Factory.ReleaseGates();
        await Task.WhenAll(waitingForEnvironment, stopWhileCreating);
        Assert(waitingForEnvironment.Result.Outcome == SessionOperationOutcome.Cancelled && !h.Sessions.IsActive(h.Ids[1]) &&
               h.Pool.EnvironmentCount == 0 && h.Sessions.GetStatus(h.Ids[1]) == ProfileSessionStatus.Sleeping &&
               !h.Hosts.Last(h.Ids[1]).AttachStarted,
            "Stopping (to sleep) while the environment is still being created releases the lease it receives and never creates the browser control.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestStopWaitsForBrowserExitAndKeepsProfileDataAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 1);
        string id = h.Ids[0];
        string marker = h.WriteMarker(id);
        await h.Orchestrator.StartAsync(id, SessionPresence.Visible);
        h.Exits.Hold = true;
        Task<SessionOperationResult> stop = h.Orchestrator.StopAsync(id);
        FakeHost host = h.Hosts.Last(id);
        Assert(!stop.IsCompleted && host.Closed && h.Pool.EnvironmentCount == 0 && h.Sessions.GetStatus(id) == ProfileSessionStatus.Stopping,
            "Stop closes the browser and releases the environment first.");
        Assert((await h.Orchestrator.StartAsync(id)).Decision == SessionStartDecision.AlreadyActive,
            "The profile stays claimed until its browser process has exited, so a restart cannot overlap the old process.");
        h.Exits.ExitAll();
        Assert((await stop).Succeeded && !h.Sessions.IsActive(id) && h.Orchestrator.Slots.SlotOf(id) is null,
            "Once the browser exits the profile is released.");
        Assert(File.ReadAllText(marker) == "synthetic" && h.Registry.Find(id) is not null,
            "Closing a session never deletes or changes the profile or its data.");
        Assert((await h.Orchestrator.StopAsync(id)).Outcome == SessionOperationOutcome.NotActive, "Stopping a stopped profile is a no-op.");
        h.Exits.Hold = false;
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestSleepIsExplicitAndHoldsNoCapacityAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(1), syntheticProfiles: 2);
        await h.Orchestrator.StartAsync(h.Ids[0]);
        await h.Orchestrator.StopAsync(h.Ids[0], sleep: true);
        Assert(h.Sessions.GetStatus(h.Ids[0]) == ProfileSessionStatus.Sleeping && h.Sessions.Counts() is { Sleeping: 1, Active: 0 },
            "A session put to sleep is stopped and remembered as sleeping.");
        Assert((await h.Orchestrator.StartAsync(h.Ids[1])).Succeeded, "A sleeping profile holds no capacity.");
        await h.Orchestrator.StopAsync(h.Ids[1]);
        Assert((await h.Orchestrator.StartAsync(h.Ids[0])).Succeeded && h.Sessions.GetStatus(h.Ids[0]) == ProfileSessionStatus.Running,
            "Waking is an explicit start; it clears the sleeping mark.");
        AssertThrows<InvalidOperationException>(() => h.Sessions.MarkSleeping(h.Ids[0]));
        Assert(true, "A running session cannot be marked sleeping without being stopped.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestFaultedSessionRetryAndRecoveryAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 2);
        string id = h.Ids[0];
        await h.Orchestrator.StartAsync(id, SessionPresence.Visible, 2);
        await h.Orchestrator.StartAsync(h.Ids[1], SessionPresence.Visible);
        h.Hosts.Last(id).Raise(BrowserHostEvent.BrowserProcessExited);
        Assert(h.Sessions.GetStatus(id) == ProfileSessionStatus.Faulted && h.Sessions.IsActive(id) &&
               h.Sessions.GetStatus(h.Ids[1]) == ProfileSessionStatus.Running,
            "A browser crash marks only that session Faulted; it keeps its capacity and the other session is unaffected.");
        h.Hosts.Last(id).Raise(BrowserHostEvent.Recovered);
        Assert(h.Sessions.GetStatus(id) == ProfileSessionStatus.Running, "A successful navigation after the crash recovers it.");
        h.Hosts.Last(id).Raise(BrowserHostEvent.BrowserProcessExited);
        FakeHost crashed = h.Hosts.Last(id);
        SessionOperationResult retried = await h.Orchestrator.RetryAsync(id);
        Assert(retried.Succeeded && crashed.Closed && h.Hosts.Last(id) != crashed && h.Orchestrator.Slots.SlotOf(id) == 2 &&
               h.Sessions.GetStatus(id) == ProfileSessionStatus.Running && h.Pool.EnvironmentCount == 2,
            "Retry of a faulted session replaces its browser with a fresh environment and returns it to its slot.");
        crashed.Raise(BrowserHostEvent.BrowserProcessExited);
        Assert(h.Sessions.GetStatus(id) == ProfileSessionStatus.Running,
            "Events from a closed browser no longer affect the profile's new session.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestPresentationNeverStartsOrStopsSessionsAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 5);
        Assert(h.Orchestrator.Show(h.Ids[0]).Outcome == SessionOperationOutcome.NotActive && h.Sessions.ActiveCount == 0,
            "Showing a saved profile that is not running does not start it.");
        for (int i = 0; i < 4; i++) await h.Orchestrator.StartAsync(h.Ids[i]);
        SessionOperationResult a = h.Orchestrator.Show(h.Ids[0], 0);
        SessionOperationResult b = h.Orchestrator.Show(h.Ids[1], 0);
        Assert(a.Succeeded && b.Succeeded && b.DisplacedProfileId == h.Ids[0] && h.Sessions.GetStatus(h.Ids[0]) == ProfileSessionStatus.Running &&
               !h.Hosts.Last(h.Ids[0]).Visible && h.Hosts.Last(h.Ids[1]).Visible,
            "Showing into an occupied slot moves the occupant to the background; it keeps running.");
        h.Orchestrator.Show(h.Ids[1], 3);
        Assert(h.Orchestrator.Slots.SlotOf(h.Ids[1]) == 3 && h.Orchestrator.Slots[0] is null,
            "Showing a visible session in another slot moves it; it is in one slot at most.");
        foreach (int slot in new[] { 0, 1, 2 }) h.Orchestrator.AssignToSlot(slot, h.Ids[slot == 0 ? 0 : slot == 1 ? 2 : 3]);
        Assert(h.Orchestrator.Show(h.Ids[0]).Slot == 0 && h.Sessions.Counts() is { Visible: 4, Background: 0 },
            "Assigning to slots shows sessions; the counts follow presentation.");
        h.Orchestrator.MoveToBackground(h.Ids[2]);
        Assert(h.Sessions.Counts() is { Visible: 3, Background: 1, Active: 4 } && h.Orchestrator.Slots.SlotOf(h.Ids[2]) is null &&
               !h.Hosts.Last(h.Ids[2]).Visible,
            "Moving to the background hides the session and frees its slot; it keeps running and keeps its capacity.");
        await h.Orchestrator.StopAsync(h.Ids[3]);
        await h.Orchestrator.StartAsync(h.Ids[4]);
        h.Orchestrator.Show(h.Ids[2]);
        h.Orchestrator.ResizeLayout(2);
        Assert(h.Orchestrator.Show(h.Ids[4]).Outcome == SessionOperationOutcome.NoFreeSlot && h.Sessions.GetStatus(h.Ids[4]) == ProfileSessionStatus.Running,
            "With every slot taken and no slot requested, Show refuses rather than replacing anything.");
        Assert(h.Hosts.Created.Count == 5 && h.Hosts.Created.Count(host => host.Closed) == 1,
            "Layout changes created and destroyed no browser: only the explicit start and stop did.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestResizeAndRemoveFromSlotKeepSessionsAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 4);
        for (int i = 0; i < 4; i++) await h.Orchestrator.StartAsync(h.Ids[i], SessionPresence.Visible);
        IReadOnlyList<string> displaced = h.Orchestrator.ResizeLayout(2);
        Assert(displaced.SequenceEqual(new[] { h.Ids[2], h.Ids[3] }) && h.Sessions.Counts() is { Active: 4, Visible: 2, Background: 2 } &&
               !h.Hosts.Last(h.Ids[3]).Visible,
            "Shrinking the layout moves the sessions in removed slots to the background; none stops.");
        h.Orchestrator.ResizeLayout(4);
        Assert(h.Orchestrator.Slots[2] is null && h.Sessions.Counts().Visible == 2,
            "Growing the layout adds empty slots; it does not show or start anything.");
        SessionOperationResult removed = h.Orchestrator.RemoveFromSlot(0);
        Assert(removed.Succeeded && h.Sessions.GetStatus(h.Ids[0]) == ProfileSessionStatus.Running && h.Orchestrator.Slots[0] is null &&
               h.Registry.Find(h.Ids[0]) is not null,
            "Removing a session from a slot keeps both the session and the saved profile.");
        Assert(h.Orchestrator.RemoveFromSlot(0).Outcome == SessionOperationOutcome.NotApplicable, "Removing from an empty slot is a no-op.");
        AssertThrows<ArgumentOutOfRangeException>(() => h.Orchestrator.ResizeLayout(LayoutSlots.MaxSlotCount + 1));
        AssertThrows<ArgumentOutOfRangeException>(() => h.Orchestrator.ResizeLayout(0));
        Assert(true, "Layouts have between 1 and 16 slots.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestDowngradeIsDeterministicAndStopsNothingAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 4);
        foreach (string id in h.Ids) await h.Orchestrator.StartAsync(id);
        h.Sessions.UpdateMaxSessions(1);
        Assert(h.Sessions.Counts() is { Active: 4, Running: 4, OverLimit: 3 } && h.Hosts.Created.All(host => !host.Closed),
            "A downgrade (PRO to FREE) stops no session: active games are never terminated by policy.");
        Assert(h.Sessions.OverLimitSessions.Select(handle => handle.Profile.Id).SequenceEqual(new[] { h.Ids[3], h.Ids[2], h.Ids[1] }),
            "The sessions above the new limit are reported deterministically, latest started first.");
        await h.Orchestrator.StopAsync(h.Ids[0]);
        Assert((await h.Orchestrator.StartAsync(h.Ids[0])).Decision == SessionStartDecision.LimitReached,
            "While over the limit, new starts are refused, including a restart of a session the user stopped.");
        await h.Orchestrator.StopAsync(h.Ids[3]);
        await h.Orchestrator.StopAsync(h.Ids[2]);
        Assert(h.Sessions.OverLimitSessions.Count == 0 && h.Sessions.Counts().Active == 1,
            "Once the user has stopped enough sessions the limit holds again.");
        h.Sessions.UpdateMaxSessions(4);
        Assert((await h.Orchestrator.StartAsync(h.Ids[0])).Succeeded, "An upgrade allows new starts again.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestFailuresDoNotAffectOtherProfilesAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 4);
        string[] markers = h.Ids.Select(h.WriteMarker).ToArray();
        await h.Orchestrator.StartAsync(h.Ids[0], SessionPresence.Visible);
        await h.Orchestrator.StartAsync(h.Ids[1]);
        h.Hosts.FailNext(h.Ids[2]);
        h.Hosts.CleanupThrows = true;
        SessionOperationResult failed = await h.Orchestrator.StartAsync(h.Ids[2], SessionPresence.Visible);
        h.Hosts.CleanupThrows = false;
        h.Hosts.Last(h.Ids[1]).Raise(BrowserHostEvent.BrowserProcessExited);
        Assert(failed.Outcome == SessionOperationOutcome.Failed && h.Sessions.ActiveCount == 2 &&
               h.Sessions.GetStatus(h.Ids[0]) == ProfileSessionStatus.Running && h.Sessions.GetStatus(h.Ids[1]) == ProfileSessionStatus.Faulted &&
               h.Pool.LeaseCount(h.Key(h.Ids[0])) == 1 && h.Orchestrator.Slots.SlotOf(h.Ids[0]) == 0,
            "A failed start (even with a throwing cleanup) and a crash elsewhere leave the healthy session untouched.");
        Assert((await h.Orchestrator.StartAsync(h.Ids[3])).Succeeded, "Other profiles can still start.");
        Assert(markers.All(marker => File.ReadAllText(marker) == "synthetic"), "No failure touched any profile's data.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestSharedEnvironmentStopWaitsOnlyForTheLastSessionAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 0, sharedGroupProfiles: 2);
        await h.Orchestrator.StartAsync(h.Ids[0]);
        await h.Orchestrator.StartAsync(h.Ids[1]);
        Assert(h.Pool.EnvironmentCount == 1 && h.Pool.LeaseCount(h.Key(h.Ids[0])) == 2, "Two named profiles of one group share one environment.");
        h.Exits.Hold = true;
        SessionOperationResult first = await h.Orchestrator.StopAsync(h.Ids[0]);
        Assert(first.Succeeded && h.Exits.Requested == 0 && h.Pool.EnvironmentCount == 1,
            "Stopping one profile of a shared group does not wait for the shared browser, which keeps running for the other.");
        Task<SessionOperationResult> last = h.Orchestrator.StopAsync(h.Ids[1]);
        Assert(!last.IsCompleted && h.Exits.Requested == 1, "Stopping the last profile of the group waits for the browser to exit.");
        h.Exits.ExitAll();
        await last;
        h.Exits.Hold = false;
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestShutdownCleansUpEverythingAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.SyntheticForDiagnostics(8), syntheticProfiles: 8);
        string[] markers = h.Ids.Select(h.WriteMarker).ToArray();
        for (int i = 0; i < 5; i++) await h.Orchestrator.StartAsync(h.Ids[i], i < 3 ? SessionPresence.Visible : SessionPresence.Background);
        h.Hosts.Last(h.Ids[4]).Raise(BrowserHostEvent.BrowserProcessExited);
        h.Hosts.Gate(h.Ids[5]);
        Task<SessionOperationResult> starting = h.Orchestrator.StartAsync(h.Ids[5]);
        h.Hosts.FailNext(h.Ids[6]);
        await h.Orchestrator.StartAsync(h.Ids[6]);
        Task<OrchestratorShutdownReport> shutdown = h.Orchestrator.ShutdownAsync();
        Assert((await h.Orchestrator.StartAsync(h.Ids[7])).Decision == SessionStartDecision.ShuttingDown,
            "Once shutdown begins, new starts are refused.");
        h.Hosts.Release(h.Ids[5]);
        OrchestratorShutdownReport report = await shutdown;
        Assert((await starting).Outcome == SessionOperationOutcome.Cancelled && report.SessionsStopped == 6,
            "Shutdown cancels sessions still starting and stops running, background and faulted ones.");
        Assert(h.Sessions.ActiveCount == 0 && h.Pool.EnvironmentCount == 0 && h.Hosts.Created.All(host => host.Closed) &&
               h.Orchestrator.Slots.Assignments.All(slot => slot is null),
            "After shutdown no session, environment lease, browser or slot remains.");
        Assert(markers.All(marker => File.ReadAllText(marker) == "synthetic") && h.Registry.Profiles.Count == 8,
            "Shutdown keeps every saved profile and its data.");
    }

    static async Task TestExitWaitTimeoutIsReportedAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 2, exitTimeout: TimeSpan.FromMilliseconds(50));
        await h.Orchestrator.StartAsync(h.Ids[0]);
        await h.Orchestrator.StartAsync(h.Ids[1]);
        h.Exits.Hold = true;
        OrchestratorShutdownReport report = await h.Orchestrator.ShutdownAsync();
        Assert(report is { SessionsStopped: 2, ExitWaitsTimedOut: 2 } && h.Sessions.ActiveCount == 0 && h.Pool.EnvironmentCount == 0,
            "A browser that does not report its exit in time cannot hang shutdown; the timeout is reported.");
    }

    static async Task TestOrchestratorIsUiThreadAffineAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 1);
        await AssertThrowsAsync<InvalidOperationException>(() => Task.Run(() => h.Orchestrator.StartAsync(h.Ids[0])));
        await AssertThrowsAsync<InvalidOperationException>(() => Task.Run(() => h.Orchestrator.Show(h.Ids[0])));
        await AssertThrowsAsync<InvalidOperationException>(() => Task.Run(() => h.Sessions.Counts()));
        Assert(h.Sessions.ActiveCount == 0 && h.Hosts.Created.Count == 0, "Calls from another thread are refused before they change anything.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestSyntheticSixteenSessionsAsync(string root)
    {
        var h = Harness.Create(root, SessionCapacity.SyntheticForDiagnostics(16), syntheticProfiles: 17, slotCount: 16);
        var results = await Task.WhenAll(h.Ids.Take(16).Select((id, index) =>
            h.Orchestrator.StartAsync(id, index < 4 ? SessionPresence.Visible : SessionPresence.Background)));
        Assert(results.All(result => result.Succeeded) && h.Sessions.Counts() is { Active: 16, Visible: 4, Background: 12 } &&
               h.Pool.EnvironmentCount == 16,
            "A synthetic diagnostic capacity of 16 runs 16 sessions (4 shown, 12 in the background).");
        Assert((await h.Orchestrator.StartAsync(h.Ids[16])).Decision == SessionStartDecision.LimitReached,
            "The synthetic limit is enforced like a real one.");
        await h.ShutdownAndVerifyAsync();
    }

    static async Task TestRandomisedInterleavingsKeepInvariantsAsync(string root)
    {
        var random = new Random(20261204);
        int steps = 0;
        for (int run = 0; run < 20; run++)
        {
            var h = Harness.Create(Path.Combine(root, run.ToString()), SessionCapacity.FromEntitlement(4), syntheticProfiles: 4,
                sharedGroupProfiles: 4);
            var pending = new List<Task>();
            for (int step = 0; step < 150; step++, steps++)
            {
                string id = h.Ids[random.Next(h.Ids.Count)];
                switch (random.Next(10))
                {
                    case 0 or 1:
                        int mode = random.Next(4);
                        if (mode == 0) h.Hosts.Gate(id); else if (mode == 1) h.Hosts.FailNext(id);
                        pending.Add(h.Orchestrator.StartAsync(id, random.Next(2) == 0 ? SessionPresence.Visible : SessionPresence.Background));
                        break;
                    case 2: pending.Add(h.Orchestrator.StopAsync(id, sleep: random.Next(3) == 0)); break;
                    case 3: pending.Add(h.Orchestrator.RetryAsync(id)); break;
                    case 4: h.Orchestrator.Show(id, random.Next(2) == 0 ? null : random.Next(h.Orchestrator.Slots.SlotCount)); break;
                    case 5: h.Orchestrator.MoveToBackground(id); break;
                    case 6: h.Orchestrator.RemoveFromSlot(random.Next(h.Orchestrator.Slots.SlotCount)); break;
                    case 7: h.Orchestrator.ResizeLayout(random.Next(1, 5)); break;
                    case 8: h.Hosts.ReleaseRandom(random); break;
                    default:
                        if (h.Orchestrator.HostOf(id) is FakeHost host)
                            host.Raise(random.Next(2) == 0 ? BrowserHostEvent.BrowserProcessExited : BrowserHostEvent.Recovered);
                        break;
                }
                await Task.Yield();
                h.CheckInvariants();
            }
            h.Hosts.ReleaseAll();
            await Task.WhenAll(pending);
            h.CheckInvariants();
            await h.ShutdownAndVerifyAsync(quiet: true);
        }
        Assert(true, $"{steps} randomised start/stop/retry/show/background/slot/resize/crash steps kept every invariant " +
                     "(limit, one session per profile, slots only hold running sessions, leases match sessions).");
    }

    static void TestProfileCatalogFormat(string root)
    {
        string legacyRoot = Path.Combine(root, "legacy");
        string sharedRoot = Path.Combine(root, "shared");
        Func<int, string> legacyFolder = slot => Path.Combine(legacyRoot, $"Account{slot}");
        ProfileRegistry registry = ProfileRegistry.CreateLegacy(legacyFolder);
        registry.Add(new SavedProfile("named-1", "Named 1", "default", new SharedEnvironmentStorage("g1", Path.Combine(sharedRoot, "Group1"), "One"), null));
        registry.Add(new SavedProfile("named-2", "Named 2", "default", new SharedEnvironmentStorage("g1", Path.Combine(sharedRoot, "Group1"), "Two"), null));
        string json = ProfileCatalog.Serialize(registry, sharedRoot);
        Assert(json.Contains("\"schemaVersion\": 1") && !json.Contains(root, StringComparison.OrdinalIgnoreCase) && !json.Contains(":\\\\"),
            "The catalogue format is versioned and holds no absolute path.");
        ProfileRegistry restored = ProfileCatalog.Deserialize(json, legacyFolder, sharedRoot);
        Assert(restored.Profiles.Count == 6 && restored.Find("named-2")!.Storage == registry.Find("named-2")!.Storage &&
               restored.ForLegacySlot(3)!.Storage == registry.ForLegacySlot(3)!.Storage,
            "A catalogue round-trips legacy and named profiles exactly.");
        Assert(!Directory.Exists(root), "Reading and writing the catalogue format creates no folder or file.");

        string other = Path.Combine(root, "elsewhere");
        Assert(ProfileCatalog.Deserialize(json, slot => Path.Combine(other, $"Account{slot}"), sharedRoot).ForLegacySlot(1)!.Storage.UserDataFolder
                   .StartsWith(other, StringComparison.Ordinal),
            "Legacy accounts always resolve to the 1.x folders; a catalogue cannot redirect them.");
        foreach (string bad in new[]
                 {
                     json.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2"),
                     json.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 0"),
                     json.Replace("\"Group1\"", "\"..\""),
                     json.Replace("\"Group1\"", "\"C:\\\\Users\""),
                     json.Replace("\"Group1\"", "\"a\\\\b\""),
                     json.Replace("\"legacy-account-2\"", "\"legacy-account-9\""),
                     json.Replace("\"Two\"", "\"One\""),
                     "{ not json",
                     "null"
                 })
        {
            AssertThrows<ProfileCatalogException>(() => ProfileCatalog.Deserialize(bad, legacyFolder, sharedRoot));
        }
        Assert(true, "Newer schemas, path escapes, absolute paths, mismatched legacy ids, shared storage and malformed documents are refused.");
    }

    // ---------------------------------------------------------------- resource sampler

    static void TestSamplerCountsEachProcessOnce()
    {
        var source = new FakeProcessSource();
        source.Processes.AddRange(new[]
        {
            new MonitoredProcess(10, MonitoredProcessKind.Host, null),
            new MonitoredProcess(10, MonitoredProcessKind.Host, null),
            new MonitoredProcess(20, MonitoredProcessKind.Browser, "A"),
            new MonitoredProcess(21, MonitoredProcessKind.Renderer, "A"),
            new MonitoredProcess(22, MonitoredProcessKind.Renderer, "A"),
            new MonitoredProcess(23, MonitoredProcessKind.Gpu, "A"),
            new MonitoredProcess(30, MonitoredProcessKind.Browser, "B"),
            new MonitoredProcess(31, MonitoredProcessKind.Renderer, "B"),
            new MonitoredProcess(31, MonitoredProcessKind.Renderer, "B")
        });
        var reader = new FakeCounterReader();
        foreach (int pid in new[] { 10, 20, 21, 22, 23, 30, 31 }) reader.Set(pid, commitMb: pid, workingSetMb: pid / 2);
        var sampler = new ResourceSampler(source, reader, new FakeSystemReader(),
            sessionsByEnvironment: () => new Dictionary<string, int> { ["A"] = 2, ["B"] = 1 });
        ResourceSnapshot snapshot = sampler.Sample();
        Assert(snapshot.Status == SampleStatus.Complete && snapshot.Processes == 7 &&
               snapshot.PrivateCommitBytes == Mb(10 + 20 + 21 + 22 + 23 + 30 + 31) && snapshot.HostPrivateCommitBytes == Mb(10),
            "Each process is counted once, even when reported twice.");
        Assert(snapshot.PrivateWorkingSetBytes == Mb(5 + 10 + 10 + 11 + 11 + 15 + 15),
            "Private working set (physical RAM) is reported separately from private commit.");
        EnvironmentResources a = snapshot.Environments.Single(environment => environment.EnvironmentKey == "A");
        Assert(a is { Sessions: 2, Processes: 4 } && a.SharedOverheadCommitBytes == Mb(20 + 23) && a.RendererCommitBytes == Mb(21 + 22) &&
               a.EstimatedCommitPerSessionBytes == Mb(20 + 23 + 21 + 22) / 2,
            "Per environment: shared overhead, renderers and a per-session estimate (labelled an estimate).");
        Assert(snapshot.ProcessesByKind[MonitoredProcessKind.Renderer] == 3 && snapshot.ProcessesByKind[MonitoredProcessKind.Host] == 1,
            "Process counts by kind use unique processes.");
    }

    static void TestSamplerCpuDeltasAndPidReuse()
    {
        var clock = new FakeClock();
        var source = new FakeProcessSource();
        source.Processes.AddRange(new[] { new MonitoredProcess(1, MonitoredProcessKind.Host, null), new MonitoredProcess(2, MonitoredProcessKind.Renderer, "A") });
        var reader = new FakeCounterReader();
        reader.Set(1, 100, 50, created: clock.Ticks(-3600), cpuSeconds: 100);
        reader.Set(2, 100, 50, created: clock.Ticks(-3600), cpuSeconds: 50);
        var sampler = new ResourceSampler(source, reader, clock: clock.Now, logicalProcessors: 4);
        Assert(sampler.Sample().CpuPercentOfMachine is null, "The first sample has no CPU figure (no interval yet).");

        clock.Advance(10);
        reader.Set(1, 100, 50, created: clock.Ticks(-3610), cpuSeconds: 102);
        reader.Set(2, 100, 50, created: clock.Ticks(-3610), cpuSeconds: 52);
        Assert(sampler.Sample().CpuPercentOfMachine == 10.0, "CPU is the delta over the interval as a share of all logical processors (4 s of 40 s).");

        clock.Advance(10);
        reader.Set(1, 100, 50, created: clock.Ticks(-3620), cpuSeconds: 104);
        reader.Set(2, 100, 50, created: clock.Ticks(-5), cpuSeconds: 1);
        Assert(sampler.Sample().CpuPercentOfMachine == 7.5,
            "A reused PID (new creation time) is a new process: its whole CPU time counts, never a negative delta against the old one.");

        clock.Advance(10);
        source.Processes.RemoveAt(1);
        reader.Set(1, 100, 50, created: clock.Ticks(-3630), cpuSeconds: 104);
        Assert(sampler.Sample() is { CpuPercentOfMachine: 0.0, Processes: 1, Status: SampleStatus.Complete },
            "An exited process simply drops out of the next sample.");
    }

    static void TestSamplerContainsFailures()
    {
        var source = new FakeProcessSource();
        source.Processes.AddRange(new[]
        {
            new MonitoredProcess(1, MonitoredProcessKind.Host, null),
            new MonitoredProcess(2, MonitoredProcessKind.Renderer, "A"),
            new MonitoredProcess(3, MonitoredProcessKind.Renderer, "A")
        });
        var reader = new FakeCounterReader();
        reader.Set(1, 100, 50);
        reader.Set(3, 30, 10);
        reader.Throwing.Add(2);
        var sampler = new ResourceSampler(source, reader, new FakeSystemReader { Throws = true },
            sessions: () => throw new InvalidOperationException("synthetic"), sessionsByEnvironment: () => throw new InvalidOperationException("synthetic"));
        ResourceSnapshot partial = sampler.Sample();
        Assert(partial is { Status: SampleStatus.Partial, InaccessibleProcesses: 1, System: null, Sessions: null } &&
               partial.PrivateCommitBytes == Mb(130),
            "Unreadable processes (access denied, exited, reader errors) and failing system or session readers yield a Partial sample, not an exception.");

        reader.Remove(3);
        Assert(sampler.Sample() is { Status: SampleStatus.Partial, InaccessibleProcesses: 2 }, "A process that exits between discovery and reading is counted as inaccessible.");

        source.Throws = true;
        ResourceSnapshot failed = sampler.Sample();
        Assert(failed is { Status: SampleStatus.Failed, FailureType: "InvalidOperationException", Processes: 0, PrivateCommitBytes: 0 },
            "A failed discovery yields a Failed sample with the error type only.");
        source.Throws = false;
        reader.Set(2, 20, 10);
        reader.Throwing.Clear();
        Assert(sampler.Sample().Status == SampleStatus.Partial && sampler.Sample().InaccessibleProcesses == 1,
            "The sampler keeps working after failures.");
        Assert(sampler.Sample().SamplingCost >= TimeSpan.Zero, "Each sample records its own cost.");
    }

    static void TestPressureClassification()
    {
        static SystemMemoryInfo System(int load, double commitShare, bool low = false) =>
            new(16L << 30, 4L << 30, (long)((32L << 30) * commitShare), 32L << 30, load, low);
        // Phase 5D.1 (I1): the legacy helper keeps its old mapping for compatibility but is obsolete; snapshots use the
        // nullable classification, so unknown pressure is never reported as Normal.
        Assert(ResourceSampler.AvailablePressureOf(null) is null, "No system reading means no pressure claim (null, not Normal).");
#pragma warning disable CS0618
        Assert(ResourceSampler.PressureOf(null) == MemoryPressure.Normal, "The obsolete legacy helper still maps unknown to Normal.");
        Assert(ResourceSampler.PressureOf(System(50, 0.5)) == MemoryPressure.Normal, "Half RAM and half commit is normal.");
        Assert(ResourceSampler.PressureOf(System(85, 0.5)) == MemoryPressure.Elevated, "85 % RAM load is elevated.");
        Assert(ResourceSampler.PressureOf(System(50, 0.85)) == MemoryPressure.Elevated, "85 % of the commit limit is elevated even with free RAM.");
        Assert(ResourceSampler.PressureOf(System(50, 0.95)) == MemoryPressure.High, "95 % of the commit limit is high pressure: allocations can fail with free RAM.");
        Assert(ResourceSampler.PressureOf(System(92, 0.5)) == MemoryPressure.High, "92 % RAM load is high pressure.");
        Assert(ResourceSampler.PressureOf(System(40, 0.4, low: true)) == MemoryPressure.High, "Windows' low-memory signal is high pressure.");
#pragma warning restore CS0618
    }

    // ---------------------------------------------------------------- budget policy

    static void TestBudgetPresets()
    {
        const long GiB = 1L << 30;
        var expected = new Dictionary<MemoryBudgetPreset, long>
        {
            [MemoryBudgetPreset.Gb2] = 2, [MemoryBudgetPreset.Gb3] = 3, [MemoryBudgetPreset.Gb4] = 4, [MemoryBudgetPreset.Gb6] = 6,
            [MemoryBudgetPreset.Gb8] = 8, [MemoryBudgetPreset.Gb12] = 12, [MemoryBudgetPreset.Gb16] = 16
        };
        Assert(expected.All(pair => MemoryBudgetPolicy.Resolve(pair.Key, 16 * GiB) == pair.Value * GiB),
            "Fixed presets are 2, 3, 4, 6, 8, 12 and 16 GiB whatever the machine.");
        Assert(MemoryBudgetPolicy.Resolve(MemoryBudgetPreset.Unlimited, 16 * GiB) is null, "Unlimited has no budget.");
        var automatic = new[] { (4L, 2L), (8L, 2L), (12L, 3L), (16L, 4L), (24L, 6L), (32L, 8L), (48L, 12L), (64L, 16L), (128L, 16L) };
        Assert(automatic.All(pair => MemoryBudgetPolicy.Resolve(MemoryBudgetPreset.Automatic, pair.Item1 * GiB) == pair.Item2 * GiB),
            "Automatic is the largest preset within a quarter of physical RAM (2 GiB minimum, 16 GiB maximum).");
    }

    static void TestBudgetHysteresisDwellAndCooldown()
    {
        var policy = new MemoryBudgetPolicy();
        const long budget = 1000;
        var context = new BudgetContext(1, 1, false);
        var t0 = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var samples = new List<BudgetSample>();
        MemoryBudgetState state = MemoryBudgetState.Initial;
        BudgetEvaluation Step(int second, long commit, MemoryPressure pressure = MemoryPressure.Normal)
        {
            DateTimeOffset at = t0.AddSeconds(second);
            samples.Add(new BudgetSample(at, commit, pressure));
            BudgetEvaluation evaluation = policy.Evaluate(state, samples, budget, context, at);
            state = evaluation.State;
            return evaluation;
        }

        Assert(Step(0, 900).Basis == "insufficient samples" && Step(5, 900).Status == BudgetStatus.Normal,
            "Fewer than three samples never change the status.");
        Assert(Step(10, 900).Status == BudgetStatus.Normal && Step(35, 900).Status == BudgetStatus.Normal,
            "Crossing a threshold starts a dwell period; the status does not change at once.");
        BudgetEvaluation approaching = Step(40, 900);
        Assert(approaching is { Status: BudgetStatus.Approaching, Notify: true } && approaching.FractionOfBudget == 0.9,
            "After 30 s above 85 % of the budget the status is Approaching and the user is told once.");
        bool held = true;
        for (int s = 45; s <= 110; s += 5) held &= Step(s, 820) is { Status: BudgetStatus.Approaching, Notify: false };
        Assert(held && state.Candidate is null,
            "Hysteresis: with the median at 82 % (between the 80 % exit and 85 % entry thresholds) Approaching holds, without repeat notices.");
        for (int s = 115; s <= 190; s += 5) Step(s, 790);
        Assert(state.Status == BudgetStatus.Normal, "Below 80 % for the dwell period the status returns to Normal.");

        samples.Clear();
        state = MemoryBudgetState.Initial;
        bool leftNormal = false;
        for (int s = 0; s <= 150; s += 5) leftNormal |= Step(s, s == 25 ? 5000 : 500).Status != BudgetStatus.Normal;
        Assert(!leftNormal, "A single tenfold spike never changes the status while it is in the window: the median ignores brief peaks.");

        samples.Clear();
        state = MemoryBudgetState.Initial;
        BudgetEvaluation last = Step(0, 1100);
        for (int s = 5; s <= 40; s += 5) last = Step(s, 1100);
        Assert(last is { Status: BudgetStatus.Exceeded, Notify: true }, "Above the budget for the dwell period the status is Exceeded.");
        bool exceededHeld = true;
        for (int s = 45; s <= 120; s += 5) exceededHeld &= Step(s, 970).Status == BudgetStatus.Exceeded;
        Assert(exceededHeld, "Hysteresis: with the median at 97 % (between the 95 % exit and 100 % entry thresholds) Exceeded holds.");
        bool notified = false;
        for (int s = 125; s < 600; s += 5) notified |= Step(s, 1100).Notify;
        Assert(!notified, "The same status is not announced again within the 10-minute cooldown.");
        Assert(Step(645, 1100).Notify, "After the cooldown it is announced again.");

        samples.Clear();
        state = MemoryBudgetState.Initial;
        for (int s = 0; s <= 40; s += 5) Step(s, 900);
        Assert(state is { Status: BudgetStatus.Approaching, LastNotifiedStatus: BudgetStatus.Approaching }, "Approaching was announced.");
        bool escalated = false;
        for (int s = 45; s <= 120; s += 5) escalated |= Step(s, 1200).Notify && state.Status == BudgetStatus.Exceeded;
        Assert(escalated, "An escalation to Exceeded is announced at once, inside the cooldown of the earlier notice.");

        samples.Clear();
        state = MemoryBudgetState.Initial;
        for (int s = 0; s <= 60; s += 5)
        {
            samples.Add(new BudgetSample(t0.AddSeconds(s), 100_000, MemoryPressure.Normal));
            state = policy.Evaluate(state, samples, null, context, t0.AddSeconds(s)).State;
        }
        Assert(state.Status == BudgetStatus.Normal, "Unlimited never reports budget status, however high the commit.");
        BudgetEvaluation old = policy.Evaluate(state, samples, budget, context, t0.AddMinutes(10));
        Assert(old.Basis == "insufficient samples", "Samples older than the 60 s window are ignored.");
    }

    static void TestBudgetPressureAndRecommendations()
    {
        var policy = new MemoryBudgetPolicy();
        var t0 = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        BudgetEvaluation Run(Func<int, MemoryPressure> pressure, long commit, long? budget, BudgetContext context)
        {
            var samples = new List<BudgetSample>();
            MemoryBudgetState state = MemoryBudgetState.Initial;
            BudgetEvaluation evaluation = null!;
            for (int i = 0; i <= 10; i++)
            {
                samples.Add(new BudgetSample(t0.AddSeconds(i * 5), commit, pressure(i)));
                evaluation = policy.Evaluate(state, samples, budget, context, t0.AddSeconds(i * 5));
                state = evaluation.State;
            }
            return evaluation;
        }

        var withBackground = new BudgetContext(2, 2, false);
        Assert(Run(i => i % 3 == 0 ? MemoryPressure.High : MemoryPressure.Normal, 100, 1000, withBackground).Status == BudgetStatus.Normal,
            "A minority of high-pressure samples does not raise System memory pressure.");
        BudgetEvaluation pressure = Run(_ => MemoryPressure.High, 100, null, withBackground);
        Assert(pressure.Status == BudgetStatus.SystemPressure &&
               pressure.Recommendations.Select(r => r.Code).SequenceEqual(new[]
                   { "lower-memory-target-for-hidden-sessions", "sleep-a-background-session", "close-other-applications" }),
            "Sustained OS pressure is reported even under an Unlimited budget, with advice only.");
        BudgetEvaluation approaching = Run(_ => MemoryPressure.Normal, 900, 1000, withBackground);
        Assert(approaching.Recommendations.Single() == new BudgetRecommendation(RecommendationKind.SafeOptimization, "lower-memory-target-for-hidden-sessions"),
            "Approaching recommends only a reversible safe optimisation.");
        BudgetEvaluation exceeded = Run(_ => MemoryPressure.Normal, 1200, 1000, new BudgetContext(2, 2, HiddenSessionsAlreadyLow: true));
        Assert(exceeded.Recommendations.Single() == new BudgetRecommendation(RecommendationKind.UserConfirmedAction, "sleep-a-background-session"),
            "Exceeded recommends a user-confirmed action; a safe optimisation already in effect is not recommended again.");
        BudgetEvaluation noBackground = Run(_ => MemoryPressure.Normal, 1200, 1000, new BudgetContext(0, 4, false));
        Assert(noBackground.Recommendations.Single().Code == "close-or-sleep-a-session",
            "With nothing in the background the advice is to close or sleep a session of the user's choice.");
        Assert(Run(_ => MemoryPressure.Normal, 100, 1000, withBackground).Recommendations.Count == 0, "Normal gives no advice.");
    }

    static void TestBudgetPolicyIsPureAdvice()
    {
        Type type = typeof(MemoryBudgetPolicy);
        bool referencesSessions = type.GetMethods().SelectMany(method => method.GetParameters().Select(p => p.ParameterType).Append(method.ReturnType))
            .Concat(type.GetConstructors().SelectMany(ctor => ctor.GetParameters().Select(p => p.ParameterType)))
            .Concat(type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Select(f => f.FieldType))
            .Any(t => t.Namespace == typeof(SessionManager).Namespace);
        Assert(!referencesSessions,
            "The budget policy cannot act: it holds and receives no session, orchestrator or process object, only numbers.");
    }

    // ---------------------------------------------------------------- harness

    static long Mb(long value) => value << 20;

    internal sealed class Harness
    {
        public required ProfileRegistry Registry { get; init; }
        public required SessionManager Sessions { get; init; }
        public required BrowserEnvironmentPool<FakeEnvironment> Pool { get; init; }
        public required FakeEnvironmentFactory Factory { get; init; }
        public required FakeHostFactory Hosts { get; init; }
        public required FakeExitObserver Exits { get; init; }
        public required SessionOrchestrator<FakeEnvironment> Orchestrator { get; init; }
        public required IReadOnlyList<string> Ids { get; init; }

        public static Harness Create(string root, SessionCapacity capacity, int syntheticProfiles, int sharedGroupProfiles = 0,
            TimeSpan? exitTimeout = null, int slotCount = LayoutSlots.DefaultSlotCount)
        {
            var registry = new ProfileRegistry();
            var ids = new List<string>();
            for (int i = 1; i <= syntheticProfiles; i++)
            {
                registry.Add(new SavedProfile($"synthetic-{i}", $"Synthetic {i}", "default",
                    new LegacyEnvironmentStorage(Path.Combine(root, $"Synthetic{i}")), null));
                ids.Add($"synthetic-{i}");
            }
            for (int i = 1; i <= sharedGroupProfiles; i++)
            {
                registry.Add(new SavedProfile($"named-{i}", $"Named {i}", "default",
                    new SharedEnvironmentStorage("group", Path.Combine(root, "Group"), $"P{i}"), null));
                ids.Add($"named-{i}");
            }
            var sessions = new SessionManager(registry, capacity, new ThreadBoundUi());
            var factory = new FakeEnvironmentFactory();
            var pool = new BrowserEnvironmentPool<FakeEnvironment>(factory);
            var hosts = new FakeHostFactory();
            var exits = new FakeExitObserver();
            return new Harness
            {
                Registry = registry, Sessions = sessions, Pool = pool, Factory = factory, Hosts = hosts, Exits = exits, Ids = ids,
                Orchestrator = new SessionOrchestrator<FakeEnvironment>(sessions, pool, new LayoutSlots(slotCount), hosts, exits,
                    exitTimeout ?? TimeSpan.FromSeconds(5))
            };
        }

        public string Key(string id) => Registry.Get(id).Storage.EnvironmentKey;

        public string WriteMarker(string id)
        {
            string folder = Registry.Get(id).Storage.UserDataFolder;
            Directory.CreateDirectory(folder);
            string marker = Path.Combine(folder, "synthetic-marker.txt");
            File.WriteAllText(marker, "synthetic");
            return marker;
        }

        public void CheckInvariants()
        {
            SessionCounts counts = Sessions.Counts();
            if (counts.Active > Sessions.MaxSessions) throw new InvalidOperationException("Active sessions exceed the limit.");
            string?[] shown = Orchestrator.Slots.Assignments.Where(id => id is not null).ToArray();
            if (shown.Distinct().Count() != shown.Length) throw new InvalidOperationException("A profile is in two slots.");
            foreach (string? id in shown)
            {
                if (Sessions.GetStatus(id!) is not (ProfileSessionStatus.Running or ProfileSessionStatus.Faulted))
                    throw new InvalidOperationException($"Slot holds '{id}', which is {Sessions.GetStatus(id!)}.");
                if (Sessions.Find(id!)!.Presence != SessionPresence.Visible) throw new InvalidOperationException("A shown session is not marked visible.");
            }
            int leases = Ids.Select(Key).Distinct().Sum(key => Pool.LeaseCount(key));
            if (leases > counts.Active) throw new InvalidOperationException("More environment leases than active sessions.");
            if (Hosts.Created.Count(host => host.Visible) != counts.Visible)
                throw new InvalidOperationException("Visible browsers do not match visible sessions.");
        }

        public async Task ShutdownAndVerifyAsync(bool quiet = false)
        {
            Hosts.ReleaseAll();
            Exits.Hold = false;
            Exits.ExitAll();
            await Orchestrator.ShutdownAsync();
            if (Sessions.ActiveCount != 0 || Pool.EnvironmentCount != 0 || Hosts.Created.Any(host => !host.Closed))
                throw new InvalidOperationException("Shutdown left a session, environment or browser behind.");
            if (!quiet) Console.WriteLine("  (shutdown verified: no session, environment or browser left)");
        }
    }

    internal sealed class ThreadBoundUi : IUiThreadAccess
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;
        public bool CheckAccess() => Environment.CurrentManagedThreadId == _thread;
    }

    internal sealed class FakeEnvironment(string folder)
    {
        public string Folder { get; } = folder;
    }

    internal sealed class FakeEnvironmentFactory : IBrowserEnvironmentFactory<FakeEnvironment>
    {
        private readonly List<TaskCompletionSource> _gates = [];
        public bool FailNext { get; set; }
        public bool HoldCreation { get; set; }

        public Task<FakeEnvironment> CreateAsync(string userDataFolder) => CreateCoreAsync(userDataFolder, HoldCreation);

        public void ReleaseGates()
        {
            foreach (TaskCompletionSource gate in _gates) gate.TrySetResult();
        }

        private async Task<FakeEnvironment> CreateCoreAsync(string userDataFolder, bool hold)
        {
            if (hold)
            {
                var release = new TaskCompletionSource();
                _gates.Add(release);
                await release.Task;
            }
            else
            {
                await Task.Yield();
            }
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("synthetic environment failure");
            }
            return new FakeEnvironment(userDataFolder);
        }
    }

    internal sealed class FakeHost(string profileId, FakeHostFactory factory) : ISessionBrowserHost<FakeEnvironment>
    {
        public string ProfileId { get; } = profileId;
        public bool Visible { get; private set; }
        public bool Closed { get; private set; }
        public bool CleanedUp { get; private set; }
        public bool AttachStarted { get; private set; }
        public event EventHandler<BrowserHostEvent>? HostEvent;

        public async Task AttachAsync(EnvironmentLease<FakeEnvironment> lease)
        {
            AttachStarted = true;
            if (factory.TakeGate(ProfileId) is Task gate) await gate;
            else await Task.Yield();
            if (factory.TakeFailure(ProfileId)) throw new InvalidOperationException("synthetic controller failure");
        }

        public void CleanupAfterFailedAttach()
        {
            CleanedUp = true;
            if (factory.CleanupThrows) throw new InvalidOperationException("synthetic cleanup failure");
        }

        public void SetVisible(bool visible) => Visible = visible && !Closed;

        public void Close()
        {
            Closed = true;
            Visible = false;
        }

        public void Raise(BrowserHostEvent hostEvent) => HostEvent?.Invoke(this, hostEvent);
    }

    internal sealed class FakeHostFactory : ISessionBrowserHostFactory<FakeEnvironment>
    {
        private readonly Dictionary<string, TaskCompletionSource> _gates = new();
        private readonly Dictionary<string, TaskCompletionSource> _taken = new();
        private readonly HashSet<string> _failures = [];
        public List<FakeHost> Created { get; } = [];
        public bool CleanupThrows { get; set; }
        public bool CreateThrows { get; set; }

        public ISessionBrowserHost<FakeEnvironment> Create(SavedProfile profile)
        {
            if (CreateThrows) throw new InvalidOperationException("synthetic host creation failure");
            var host = new FakeHost(profile.Id, this);
            Created.Add(host);
            return host;
        }

        public FakeHost Last(string id) => Created.Last(host => host.ProfileId == id);
        public void Gate(string id) => _gates[id] = new TaskCompletionSource();
        public void FailNext(string id) => _failures.Add(id);

        public void Release(string id)
        {
            if (_taken.Remove(id, out TaskCompletionSource? gate)) gate.TrySetResult();
            else if (_gates.Remove(id, out gate)) gate.TrySetResult();
        }

        public void ReleaseRandom(Random random)
        {
            if (_taken.Count > 0) Release(_taken.Keys.ElementAt(random.Next(_taken.Count)));
        }

        public void ReleaseAll()
        {
            foreach (string id in _taken.Keys.Concat(_gates.Keys).ToArray()) Release(id);
        }

        internal Task? TakeGate(string id)
        {
            if (!_gates.Remove(id, out TaskCompletionSource? gate)) return null;
            _taken[id] = gate;
            return gate.Task;
        }

        internal bool TakeFailure(string id) => _failures.Remove(id);
    }

    internal sealed class FakeExitObserver : IBrowserExitObserver<FakeEnvironment>
    {
        private readonly List<TaskCompletionSource> _waiting = [];
        public bool Hold { get; set; }
        public int Requested { get; private set; }

        public Task WhenExitedAsync(FakeEnvironment environment)
        {
            Requested++;
            if (!Hold) return Task.CompletedTask;
            var exited = new TaskCompletionSource();
            _waiting.Add(exited);
            return exited.Task;
        }

        public void ExitAll()
        {
            foreach (TaskCompletionSource exited in _waiting) exited.TrySetResult();
            _waiting.Clear();
        }
    }

    internal sealed class FakeProcessSource : IMonitoredProcessSource
    {
        public List<MonitoredProcess> Processes { get; } = [];
        public bool Throws { get; set; }
        public IReadOnlyList<MonitoredProcess> Discover() => Throws ? throw new InvalidOperationException("synthetic") : Processes.ToArray();
    }

    internal sealed class FakeCounterReader : IProcessCounterReader
    {
        private readonly Dictionary<int, ProcessCounters> _counters = new();
        public HashSet<int> Throwing { get; } = [];

        public void Set(int pid, long commitMb, long workingSetMb, long created = 1, double cpuSeconds = 0) =>
            _counters[pid] = new ProcessCounters(Mb(commitMb), Mb(workingSetMb), created, TimeSpan.FromSeconds(cpuSeconds));

        public void Remove(int pid) => _counters.Remove(pid);

        public ProcessCounters? TryRead(int processId) =>
            Throwing.Contains(processId) ? throw new UnauthorizedAccessException("synthetic") : _counters.GetValueOrDefault(processId);
    }

    internal sealed class FakeSystemReader : ISystemMemoryReader
    {
        public bool Throws { get; set; }
        public SystemMemoryInfo? TryRead() => Throws
            ? throw new InvalidOperationException("synthetic")
            : new SystemMemoryInfo(16L << 30, 8L << 30, 12L << 30, 32L << 30, 50, false);
    }

    internal sealed class FakeClock
    {
        private DateTimeOffset _now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        public DateTimeOffset Now() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
        public long Ticks(int secondsFromNow) => _now.AddSeconds(secondsFromNow).UtcDateTime.ToFileTimeUtc();
    }

    /// <summary>Runs async code on one dedicated thread, like a UI dispatcher.</summary>
    internal sealed class SingleThreadContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));
        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

        public static void Run(Func<Task> body)
        {
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                var context = new SingleThreadContext();
                SetSynchronizationContext(context);
                Task task;
                try { task = body(); }
                catch (Exception exception) { failure = exception; return; }
                task.ContinueWith(_ => context._queue.CompleteAdding(), TaskScheduler.Default);
                foreach (var (callback, state) in context._queue.GetConsumingEnumerable()) callback(state);
                try { task.GetAwaiter().GetResult(); }
                catch (Exception exception) { failure = exception; }
            });
            thread.Start();
            thread.Join();
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    internal static void AssertThrows<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    internal static async Task AssertThrowsAsync<T>(Func<Task> action) where T : Exception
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
