using System.Globalization;
using PokeQuad.Presentation;
using PokeQuad.Resources;
using PokeQuad.Resources.Policy;
using PokeQuad.Sessions;

internal static class ResourceControlsTests
{
    private const long GiB = ResourceControlPreferences.BytesPerGiB;
    private static int _checks;

    internal static void Run()
    {
        Persistence();
        Measurement();
        FleetMatrix();
        BudgetTiming();
        InvalidEvidence();
        ActionsAndLifecycle();
        Console.WriteLine($"Resource controls and memory budget tests passed ({_checks} checks).");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Resource controls: " + message);
        _checks++;
        Console.WriteLine("PASS: " + message);
    }

    private static void Persistence()
    {
        string path = Path.Combine(Path.GetTempPath(), $"DRIFTR-resource-controls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        try
        {
            var store = new UiSettingsStore(path);
            Check(store.Load().ResourceControls is { Mode: PolicyMode.Performance, Budget: MemoryBudgetKind.Automatic, Disabled: false },
                "A new install selects Performance and Automatic.");
            File.WriteAllText(store.FilePath, """{"SchemaVersion":1,"Language":"Portuguese","PerformanceMode":"Balanced","MemoryBudget":"Custom"}""");
            UiSettings legacy = store.Load();
            Check(legacy.ResourceControls is { Mode: PolicyMode.Performance, Budget: MemoryBudgetKind.Automatic, CustomGiB: null } &&
                legacy.Language == UiLanguage.Portuguese,
                "Legacy unconfirmed Balanced and budget values migrate to safe defaults without resetting language.");
            var selection = new ResourceControlPreferences(ResourceControlPreferences.CurrentVersion, PolicyMode.Balanced, MemoryBudgetKind.Custom, 4.25m, false);
            Check(store.Save(legacy with { ResourceControls = selection }) &&
                new UiSettingsStore(path).Load().ResourceControls == selection &&
                selection.BudgetBytes == 4 * GiB + GiB / 4, "An explicit mode and fractional GiB round-trip atomically.");
            Check(store.Save(legacy with { ResourceControls = selection with { Disabled = true } }) &&
                new UiSettingsStore(path).Load().ResourceControls.Disabled, "Emergency disable persists across restarts.");
            Check(store.Save(legacy with { ResourceControls = ResourceControlPreferences.Default }) &&
                new UiSettingsStore(path).Load().ResourceControls == ResourceControlPreferences.Default &&
                Directory.GetFiles(path).Length == 1, "Reset restores defaults without leaving temporary files.");

            foreach (string invalid in new[] {
                """{"Mode":"Balanced","Budget":"Automatic"}""",
                """{"Version":3,"Mode":"Balanced","Budget":"Automatic"}""",
                """{"Version":0,"Mode":"Balanced","Budget":"Automatic"}""",
                """{"Version":1,"Mode":"Unknown","Budget":"Automatic"}""",
                """{"Version":1,"Mode":"Conservative","Budget":"Custom","CustomGiB":"infinite"}""",
                """{"Version":1,"Mode":"Balanced","Budget":"Custom","CustomGiB":257}""",
                """{"Version":1,"Mode":"Balanced","Budget":"Custom"}""",
                """{"Version":1,"Mode":"Balanced","Budget":"Unlimited","CustomGiB":4}""",
                "null", "[]"
            })
            {
                File.WriteAllText(store.FilePath, """{"SchemaVersion":1,"Language":"Portuguese","ResourceControls":""" + invalid + "}");
                UiSettings value = store.Load();
                Check(value.ResourceControls == ResourceControlPreferences.Default && value.Language == UiLanguage.Portuguese,
                    "Malformed or unsupported resource configuration fails closed without losing other preferences.");
            }

            // DRIFTR 2.1: a 2.0 file (version 1) never opted in, because no mode acted in 2.0. Its mode becomes Performance;
            // the budget and the emergency setting survive.
            File.WriteAllText(store.FilePath, """{"SchemaVersion":1,"Language":"Portuguese","ResourceControls":{"Version":1,"Mode":"Conservative","Budget":"Custom","CustomGiB":4,"Disabled":false}}""");
            UiSettings upgraded = store.Load();
            Check(upgraded.ResourceControls == new ResourceControlPreferences(2, PolicyMode.Performance, MemoryBudgetKind.Custom, 4m, false) &&
                upgraded.Language == UiLanguage.Portuguese,
                "A 2.0 (version 1) Conservative selection upgrades to version 2 as Performance, keeping its custom budget: it is not an opt-in.");
            File.WriteAllText(store.FilePath, """{"SchemaVersion":1,"ResourceControls":{"Version":1,"Mode":"Balanced","Budget":"Automatic","CustomGiB":null,"Disabled":true}}""");
            Check(store.Load().ResourceControls is { Version: 2, Mode: PolicyMode.Performance, Budget: MemoryBudgetKind.Automatic, Disabled: true },
                "A 2.0 emergency disable survives the upgrade (optimization stays off).");
            Check(ResourceControlPreferences.FromVersion1(ResourceControlPreferences.Default) is null &&
                ResourceControlPreferences.FromVersion1(new ResourceControlPreferences(1, PolicyMode.Balanced, MemoryBudgetKind.Custom, null, false)) is null,
                "Only valid version 1 values are upgraded.");
            Check(store.Save(upgraded with { ResourceControls = selection with { Mode = PolicyMode.Conservative } }) &&
                new UiSettingsStore(path).Load().ResourceControls.Mode == PolicyMode.Conservative,
                "A version 2 Conservative selection (confirmed in 2.1) is kept across restarts.");

            CultureInfo en = CultureInfo.GetCultureInfo("en-US"), pt = CultureInfo.GetCultureInfo("pt-BR");
            Check(ResourceControlPreferences.TryParseGiB("0.50", en, out decimal minimum) && minimum == 0.5m &&
                ResourceControlPreferences.TryParseGiB("256", en, out decimal maximum) && maximum == 256m &&
                ResourceControlPreferences.TryParseGiB("6,25", pt, out decimal localized) && localized == 6.25m,
                "Custom input accepts both bounds and the Brazilian decimal separator.");
            foreach (string invalid in new[] { "", "0", "-1", "0.49", "256.01", "2.125", "NaN", "2e1", "1,250" })
                Check(!ResourceControlPreferences.TryParseGiB(invalid, en, out _), "Invalid custom value is rejected: '" + invalid + "'.");
            Check(ResourceControlPreferences.Presets.SequenceEqual(new decimal[] { 2, 3, 4, 6, 8, 12, 16, 24, 32 }) &&
                (selection with { Budget = MemoryBudgetKind.Automatic, CustomGiB = null }).BudgetBytes is null &&
                (selection with { Budget = MemoryBudgetKind.Unlimited, CustomGiB = null }).BudgetBytes is null,
                "All nine presets are available. Automatic and Unlimited carry no fixed target.");
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static void Measurement()
    {
        var lab = new ResourceHardeningTests.Lab(census: true, system: true);
        lab.At = DateTimeOffset.UtcNow;
        lab.P(1, null, MonitoredProcessKind.Host, GiB);
        Guid first = lab.Account("first", "fixture");
        Guid second = lab.Account("second", "fixture");
        lab.P(2, first, MonitoredProcessKind.Browser, GiB / 2);
        lab.P(3, second, MonitoredProcessKind.Browser, GiB / 4);
        lab.P(4, first, MonitoredProcessKind.Gpu, GiB / 8);
        lab.P(4, second, MonitoredProcessKind.Gpu, GiB / 8);
        lab.Tree = [new(2, 1), new(3, 1), new(4, 2), new(9, 2)];
        lab.Counter(9, GiB / 2, lab.FileTime - TimeSpan.TicksPerSecond);
        ResourceSnapshot snapshot = lab.Sampler.Sample();
        AttributedResourceSnapshot sample = snapshot.Attribution!;
        TimeSpan maxAge = ResourcePolicyParameters.Default.ObservationMaxAge;
        long total = GiB + GiB / 2 + GiB / 4 + GiB / 8;
        Check(sample.Application.PrivateCommit.Value != total &&
            PolicyObservations.MeasuredApplicationRam(sample, lab.At, maxAge) == total,
            "Budget uses host plus unique browser private working set, separate from private commit and the complementary census.");
        Check(PolicyObservations.FromSnapshot(snapshot, ResourcePolicyParameters.Default).ApplicationRamBytes == total,
            "The monitor snapshot maps its fresh attributed RAM to the existing policy feed.");
        Check(PolicyObservations.MeasuredApplicationRam(sample, lab.At + maxAge + TimeSpan.FromTicks(1), maxAge) is null &&
            PolicyObservations.MeasuredApplicationRam(sample, lab.At - TimeSpan.FromSeconds(3), maxAge) is null,
            "Stale and implausibly future measurements are unavailable.");
        Check(PolicyObservations.MeasuredApplicationRam(sample with { TopologyComplete = false }, lab.At, maxAge) is null,
            "An incomplete topology makes its RAM reading unusable.");
        var metric = sample.Application.PrivateWorkingSet;
        var partial = sample with { Application = sample.Application with
            { PrivateWorkingSet = metric with { Value = 0, Measured = metric.Observed - 1, Quality = ResourceQuality.Partial } } };
        Check(PolicyObservations.MeasuredApplicationRam(partial, lab.At, maxAge) is null &&
            ResourceControlsModel.StatusFor(null, GiB, true, PolicyMode.Balanced, true, 0, 0) == MemoryBudgetStatus.Unavailable,
            "A partial zero is never treated as a complete RAM measurement or displayed as within budget.");
        Check(ResourceControlsModel.StatusFor(total, GiB, true, PolicyMode.Balanced, false, 1, 0) == MemoryBudgetStatus.Unable &&
            ResourceControlsModel.StatusFor(total, GiB, true, PolicyMode.Balanced, true, 1, 0) == MemoryBudgetStatus.Optimizing &&
            ResourceControlsModel.StatusFor(GiB, GiB, true, PolicyMode.Balanced, true, 0, 0) == MemoryBudgetStatus.Approaching,
            "Budget status distinguishes exhaustion of safe candidates, progress and the hysteresis band.");
    }

    private static void FleetMatrix()
    {
        foreach (int size in new[] { 0, 1, 4, 8, 12, 16 })
        {
            var fleet = new Fleet(size, protect: true);
            fleet.Mode = PolicyMode.Performance;
            fleet.Samples(0, 160, 2 * GiB, PhysicalPressureLevel.Elevated, commit: true);
            Check(fleet.Commands.Count == 0 && fleet.Engine.View().Counters.InvariantViolations == 0,
                $"Performance never writes Low with elevated pressure and exceeded budget ({size} sessions).");
            fleet.Mode = PolicyMode.Balanced;
            fleet.Samples(165, 285, 2 * GiB);
            int expected = Math.Max(0, size - 2);
            PolicyCommand[] low = fleet.Commands.Where(command => command.Target == MemoryTarget.Low).ToArray();
            Check(low.Length == expected && low.All(command => command.Reason == PolicyReason.SustainedBudgetExceedance) &&
                low.Zip(low.Skip(1)).All(pair => pair.Second.IssuedAt - pair.First.IssuedAt >= TimeSpan.FromSeconds(5)),
                $"Balanced uses only safe background candidates and staggers budget actions ({size} sessions).");
            Check(fleet.Engine.View().Sessions.Where(item => item.Presence == SessionPresence.Visible || item.PoppedOut)
                .All(item => item.Confirmed == MemoryTarget.Normal), $"Visible and popped-out sessions stay Normal ({size} sessions).");
        }

        var uncapped = new Fleet(4) { Budget = null };
        uncapped.Samples(0, 185, 3 * GiB, commit: true);
        Check(uncapped.Commands.Count == 0, "Commit pressure alone never triggers Balanced, even when app RAM is high.");
        uncapped.Samples(190, 240, null, PhysicalPressureLevel.Elevated);
        Check(uncapped.Commands.Count(command => command.Target == MemoryTarget.Low) == 4, "A missing app budget never disables sustained physical pressure handling.");
        var physical = new Fleet(1);
        physical.Samples(0, 120, GiB / 2, PhysicalPressureLevel.Elevated);
        Check(physical.Commands.Single() is { Target: MemoryTarget.Low, Reason: PolicyReason.SustainedPhysicalPressure },
            "Balanced can respond to sustained physical pressure while the custom budget is satisfied.");
        var conservative = new Fleet(4) { Mode = PolicyMode.Conservative };
        conservative.Samples(0, 29, 0);
        Check(conservative.Commands.Count == 0, "Conservative respects 30 seconds of background dwell below budget.");
        conservative.Step(30, 0);
        Check(conservative.Commands.Single().Reason == PolicyReason.BackgroundDwellElapsed,
            "Conservative can optimize after 30 seconds with a satisfied budget and no pressure.");
    }

    private static void BudgetTiming()
    {
        var fleet = new Fleet(1);
        fleet.Samples(0, 90, GiB);
        fleet.Samples(95, 115, 2 * GiB);
        fleet.Step(124, 2 * GiB);
        Check(fleet.Commands.Count == 0, "No Low after 29 seconds above budget, despite completed dwell.");
        fleet.Step(125, 2 * GiB);
        Check(fleet.Commands.Single() is { Target: MemoryTarget.Low, Reason: PolicyReason.SustainedBudgetExceedance },
            "Balanced emits a budget Low at 30 seconds of exceedance after 120 seconds of dwell.");
        fleet.Samples(130, 470, GiB * 95 / 100);
        Check(fleet.Commands.Count == 1, "The hysteresis band holds an existing Low without an early restoration.");
        fleet.Samples(475, 770, GiB * 9 / 10);
        fleet.Step(774, GiB * 9 / 10);
        Check(fleet.Commands.Count == 1, "299 seconds at the recovery threshold do not restore Normal.");
        fleet.Step(775, GiB * 9 / 10);
        Check(fleet.Commands[^1] is { Target: MemoryTarget.Normal, Reason: PolicyReason.BudgetRecovered },
            "Five minutes at or below 90% restores Normal.");
        var cooldown = new Fleet(1);
        cooldown.Samples(0, 120, 2 * GiB);
        cooldown.Facts[0] = cooldown.Facts[0] with { Presence = SessionPresence.Visible };
        cooldown.Step(121, 2 * GiB);
        cooldown.Facts[0] = cooldown.Facts[0] with { Presence = SessionPresence.Background };
        cooldown.Mode = PolicyMode.Conservative;
        cooldown.Samples(122, 177, 0);
        cooldown.Step(179, 0);
        Check(cooldown.Commands.Count == 2 && cooldown.Commands[1].Safety &&
            cooldown.Engine.View().Sessions[0].Reason == PolicyReason.CooldownActive,
            "Visible safety restores immediately and the existing per-session cooldown survives a mode change.");
        cooldown.Step(180, 0);
        Check(cooldown.Commands[^1].Target == MemoryTarget.Low && cooldown.Commands.Count == 3,
            "A fresh Low is allowed at the 60-second cooldown boundary.");
    }

    private static void InvalidEvidence()
    {
        var pending = new Fleet(2) { AutoAcknowledge = false };
        pending.Samples(0, 120, 2 * GiB);
        PolicyCommand low = pending.Commands.Single();
        pending.Step(121, GiB);
        Check(!pending.Engine.IsCurrentLowCommand(low) && pending.Commands[^1] is { Target: MemoryTarget.Normal, Safety: true },
            "A queued budget Low expires as soon as a valid reading satisfies the budget.");

        var coverage = new Fleet(4);
        coverage.Samples(0, 90, null, commit: true);
        coverage.Samples(95, 115, 2 * GiB);
        coverage.Step(120, null);
        coverage.Samples(125, 150, 2 * GiB);
        Check(coverage.Commands.Count == 0, "A missing measurement breaks the continuous above-budget run.");
        coverage.Step(155, 2 * GiB);
        coverage.Step(160, GiB);
        Check(coverage.Commands.Count == 1, "A satisfied budget stops further Lows immediately while the first stays in hysteresis.");
        coverage.Step(177, null, sample: false);
        coverage.Step(240, 2 * GiB);
        Check(coverage.Commands.Count == 1, "A stale sample cannot authorize a new Low and a fresh sample starts a new sustain run.");
        coverage.Samples(245, 270, 2 * GiB);
        Check(coverage.Commands.Count == 2, "A new budget Low requires renewed continuous above-budget evidence after a gap.");
        coverage.Step(287, null, sample: false);
        coverage.Step(886, null, sample: false);
        Check(coverage.Commands.Count == 3 && coverage.Commands[^1].Reason == PolicyReason.BudgetMeasurementExpired,
            "After ten minutes of continuous unknown coverage, ordinary Normal restores resume with existing staggering.");
        coverage.Step(888, null, sample: false);
        Check(coverage.Commands.Count == 4 && coverage.Commands[^1].Target == MemoryTarget.Normal,
            "The subsequent ordinary Normal restoration follows the two-second global stagger.");

        var topology = new Fleet(2);
        topology.Samples(0, 115, 2 * GiB);
        topology.Facts.RemoveAt(1);
        topology.Step(120, 2 * GiB, measuredSessions: 2);
        Check(topology.Commands.Count == 0, "A snapshot for the previous session population cannot trigger a budget Low.");
    }

    private static void ActionsAndLifecycle()
    {
        var fleet = new Fleet(2) { AutoAcknowledge = false };
        fleet.Samples(0, 120, 2 * GiB);
        PolicyCommand old = fleet.Commands.Single();
        long epoch = fleet.Engine.ModeEpoch;
        fleet.Mode = PolicyMode.Conservative;
        fleet.Step(121, 2 * GiB);
        PolicyCommand normal = fleet.Commands.Single(command => command.SessionId == old.SessionId && command.Target == MemoryTarget.Normal);
        Check(fleet.Engine.ModeEpoch > epoch && !fleet.Engine.IsCurrentLowCommand(old) && normal.Safety,
            "A mode change between two optimizing modes invalidates pending Low and asserts Normal for its generation.");
        fleet.Engine.Acknowledge(new(old.CommandId, PolicyOutcome.Applied), TimeSpan.FromSeconds(121));
        fleet.Engine.Acknowledge(new(normal.CommandId, PolicyOutcome.Failed), TimeSpan.FromSeconds(121));
        fleet.Disabled = true;
        fleet.Step(122, 2 * GiB);
        Check(fleet.Engine.View().Sessions.Any(item => item.SessionId == old.SessionId && item.RestoreUnresolved && item.Confirmed is null) &&
            fleet.Engine.View().Disabled && fleet.Commands.All(command => command.IssuedAt < TimeSpan.FromSeconds(122) || command.Target == MemoryTarget.Normal),
            "Emergency disable overrides a chosen optimizing mode. A failed Normal stays unknown and unresolved.");
        fleet.Step(126, 2 * GiB);
        PolicyCommand retry = fleet.Commands.Last(command => command.SessionId == old.SessionId);
        fleet.Engine.Acknowledge(new(retry.CommandId, PolicyOutcome.Applied), TimeSpan.FromSeconds(126));
        Check(fleet.Engine.View().Sessions.Single(item => item.SessionId == old.SessionId) is { RestoreUnresolved: false, Confirmed: MemoryTarget.Normal },
            "Only a confirmed retry clears a failed restoration.");

        var uncertain = new Fleet(1) { AutoAcknowledge = false };
        uncertain.Samples(0, 120, 2 * GiB);
        PolicyEvaluation followUp = uncertain.Engine.Acknowledge(new(uncertain.Commands.Single().CommandId,
            PolicyOutcome.Failed, "ReadbackFailed", TargetUncertain: true), TimeSpan.FromSeconds(120));
        Check(followUp.Commands.Single() is { Target: MemoryTarget.Normal, Safety: true },
            "A Low with no reliable read-back explicitly restores Normal.");
        PolicySessionFact original = uncertain.Facts[0];
        uncertain.Facts[0] = original with { SessionId = new Guid(200, 0, 0, new byte[8]), EnvironmentId = new Guid(201, 0, 0, new byte[8]) };
        uncertain.Step(121, 2 * GiB);
        Check(uncertain.Engine.View().Sessions.Single() is { Confirmed: MemoryTarget.Normal, Pending: null, RestoreUnresolved: false } newer &&
            newer.SessionId != original.SessionId, "A replacement generation starts at Normal and cannot inherit another browser's actions or failures.");
        Check(uncertain.Engine.Evaluate(new(TimeSpan.FromSeconds(122), PolicyEventKind.Shutdown, PolicyMode.Balanced,
            false, false, uncertain.Facts)).Commands.IsEmpty && uncertain.Engine.IsShutDown,
            "Shutdown retires actions without issuing any new browser command.");

        var budgetChange = new Fleet(1) { AutoAcknowledge = false };
        budgetChange.Samples(0, 120, 2 * GiB);
        PolicyCommand prior = budgetChange.Commands.Single();
        budgetChange.Budget = 3 * GiB;
        budgetChange.Step(121, 2 * GiB);
        Check(!budgetChange.Engine.IsCurrentLowCommand(prior) && budgetChange.Commands[^1].Target == MemoryTarget.Normal,
            "Editing the budget invalidates any pending Low decided for the old target.");
    }

    private sealed class Fleet
    {
        private readonly DateTimeOffset _start = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
        internal readonly PolicyEngine Engine = new(PolicyExecution.Adapter);
        internal readonly List<PolicySessionFact> Facts = [];
        internal readonly List<PolicyCommand> Commands = [];
        internal PolicyMode Mode = PolicyMode.Balanced;
        internal long? Budget = GiB;
        internal bool Disabled;
        internal bool AutoAcknowledge = true;

        internal Fleet(int count, bool protect = false)
        {
            for (int i = 0; i < count; i++)
            {
                Facts.Add(new($"fixture-{i}", new(i + 1, 0, 0, new byte[8]), new Guid(i + 101, 0, 0, new byte[8]),
                    SessionState.Running, protect && i == 0 ? SessionPresence.Visible : SessionPresence.Background, protect && i == 1));
            }
        }

        internal void Samples(int from, int until, long? ram, PhysicalPressureLevel level = PhysicalPressureLevel.Normal, bool commit = false)
        {
            for (int seconds = from; seconds <= until; seconds += 5) Step(seconds, ram, level, commit);
        }

        internal void Step(int seconds, long? ram, PhysicalPressureLevel level = PhysicalPressureLevel.Normal, bool commit = false,
            bool sample = true, int? measuredSessions = null)
        {
            TimeSpan now = TimeSpan.FromSeconds(seconds);
            PolicySample? measured = sample ? new(_start + now, level, commit,
                Facts.ToDictionary(fact => fact.ProfileId, fact => new ObservedSession(fact.SessionId, fact.EnvironmentId,
                    new BrowserIdentity(fact.SessionId.ToByteArray()[0] + 1000, 5000))), ram, measuredSessions ?? Facts.Count) : null;
            var evaluation = Engine.Evaluate(new(now, sample ? PolicyEventKind.Sample : PolicyEventKind.Tick,
                Mode, Disabled, false, Facts, measured, Budget));
            Commands.AddRange(evaluation.Commands);
            if (!AutoAcknowledge) return;
            foreach (PolicyCommand command in evaluation.Commands) Engine.Acknowledge(new(command.CommandId, PolicyOutcome.Applied), now);
        }
    }
}
