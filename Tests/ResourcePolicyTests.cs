using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using PokeQuad.Library;
using PokeQuad.Presentation;
using PokeQuad.Resources;
using PokeQuad.Resources.Policy;
using PokeQuad.Sessions;
using Lab = ResourceHardeningTests.Lab;

/// <summary>
/// DRIFTR 2.0 Phase 5E.1: the deterministic resource policy engine and its shadow-mode service. Every test drives an
/// injected monotonic clock and reproducible inputs; no WebView2, browser, real profile or real memory pressure is used.
/// After every transition the harness runs an independent invariant oracle (it does not trust the engine's validator).
/// </summary>
internal static class ResourcePolicyTests
{
    private static int _checks;
    private static long _oracleRuns;
    private static readonly DateTimeOffset Wall0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static TimeSpan Sec(double seconds) => TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    internal static void Run()
    {
        UiLanguage original = UiText.Instance.Language;
        UiText.Instance.Language = UiLanguage.English;
        try
        {
            TestParameters();
            TestClassification();
            TestConservativeDwellBoundary();
            TestBalancedDwellBoundary();
            TestSustainedPressureBoundary();
            TestRecoveryBoundary();
            TestUnknownGraceBoundary();
            TestStaleGraceBoundary();
            TestUnknownBlocksNewLow();
            TestOverridesDuringUnknownGrace();
            TestCommitOnlyPressure();
            TestPressureOscillation();
            TestVisibleProtectionAndCooldown();
            TestMinimizedApplication();
            TestMinimizedPopOut();
            TestModeTransitions();
            TestSafetyAndOrdinaryInOneEvaluation();
            TestDisableOverride();
            TestMissingMeasurements();
            TestDuplicateAndOutOfOrderSamples();
            TestClockDiscontinuities();
            TestLayoutsAndConcurrentChanges();
            TestSessionReplacementAndRetry();
            TestBrowserLossAndReplacement();
            TestStoppingAndShutdown();
            TestPendingActionsAndOutOfOrderAcks();
            TestLowFailureBackoffAndLockout();
            TestFailedRestorationStaysUnresolved();
            TestUnsupportedSuspendedTimeoutStale();
            TestExecutionSeparation();
            TestDeduplicationAndStagger();
            TestBoundedHistory();
            TestZeroAndFleetSizes();
            TestValidator();
            TestRandomizedSequences();
            TestObservationsFromSnapshots();
            TestService();
            TestProductionSeparation();
            TestShadowModel();
            TestOverhead();
            Console.WriteLine($"Phase 5E.1 resource policy tests passed ({_checks} checks; invariant oracle ran {_oracleRuns:N0} times).");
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

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Policy invariant: " + message);
    }

    // ------------------------------------------------------------------ harness

    internal sealed class Session
    {
        public required string Profile;
        public Guid Id;
        public Guid Env;
        public SessionState State = SessionState.Running;
        public SessionPresence Presence = SessionPresence.Background;
        public bool PoppedOut;
        public BrowserIdentity? Browser;
        /// <summary>Whether the next snapshot reports this generation (false: the snapshot predates it or misses it).</summary>
        public bool Reported = true;
    }

    /// <summary>
    /// Drives one engine. Shadow execution acknowledges every command as Simulated (exactly what ShadowPolicySink does);
    /// an <see cref="Adapter"/> replaces that with a deterministic fake that never touches a browser.
    /// </summary>
    internal sealed class Harness
    {
        public readonly PolicyEngine Engine;
        public readonly List<Session> Sessions = [];
        public readonly List<PolicyCommand> Commands = [];
        public readonly List<PolicyCommand> Unacknowledged = [];
        public readonly Random? Random;
        public TimeSpan Now;
        public DateTimeOffset Wall = Wall0;
        public PolicyMode Mode;
        public bool Disabled, Minimized;
        public PhysicalPressureLevel Pressure = PhysicalPressureLevel.Normal;
        public bool Commit;
        public Func<PolicyCommand, PolicyAck?>? Adapter;
        private int _pid = 1000;
        private readonly Dictionary<Guid, TimeSpan> _lastLowBySession = [];
        private TimeSpan? _lastLow;

        public Harness(PolicyMode mode, PolicyExecution execution = PolicyExecution.Shadow, ResourcePolicyParameters? parameters = null,
            Random? random = null)
        {
            Mode = mode;
            Random = random;
            Engine = new PolicyEngine(execution, parameters);
        }

        public Guid NewGuid()
        {
            if (Random is null) return Guid.NewGuid();
            var bytes = new byte[16];
            Random.NextBytes(bytes);
            return new Guid(bytes);
        }

        public Session Add(string profile, SessionPresence presence = SessionPresence.Background, SessionState state = SessionState.Running)
        {
            var session = new Session { Profile = profile, Id = NewGuid(), Env = NewGuid(), Presence = presence, State = state,
                Browser = new BrowserIdentity(++_pid, 5_000_000 + _pid) };
            Sessions.Add(session);
            return session;
        }

        public void NewBrowser(Session session) => session.Browser = new BrowserIdentity(++_pid, 5_000_000 + _pid);

        public IReadOnlyList<PolicySessionFact> Facts() => Sessions
            .Select(s => new PolicySessionFact(s.Profile, s.Id, s.Env, s.State, s.Presence, s.PoppedOut)).ToArray();

        public PolicySample MakeSample(DateTimeOffset? at = null) => new(at ?? Wall, Pressure, Commit,
            Sessions.Where(s => s.Reported).ToDictionary(s => s.Profile, s => new ObservedSession(s.Id, s.Env, s.Browser), StringComparer.Ordinal));

        public ImmutableArray<PolicyCommand> Step(PolicyEventKind kind = PolicyEventKind.Tick, PolicySample? sample = null)
        {
            PolicyEvaluation evaluation = Engine.Evaluate(new PolicyInput(Now, kind, Mode, Disabled, Minimized, Facts(), sample));
            ImmutableArray<PolicyCommand> all = Execute(evaluation.Commands);
            Oracle(all);
            return all;
        }

        /// <summary>Executes commands the way the service does, including the safety restorations an acknowledgement returns.</summary>
        private ImmutableArray<PolicyCommand> Execute(ImmutableArray<PolicyCommand> commands)
        {
            ImmutableArray<PolicyCommand>.Builder all = ImmutableArray.CreateBuilder<PolicyCommand>();
            var queue = new Queue<PolicyCommand>(commands);
            while (queue.Count > 0)
            {
                PolicyCommand command = queue.Dequeue();
                // Checked when the command is issued: a result may legitimately change the epoch (lockout, unsupported runtime).
                if (command.Target == MemoryTarget.Low) Require(command.ModeEpoch == Engine.ModeEpoch, "a Low carries the mode epoch current when it is issued");
                all.Add(command);
                Commands.Add(command);
                PolicyAck? ack = Adapter is not null ? Adapter(command)
                    : new PolicyAck(command.CommandId, Engine.Execution == PolicyExecution.Shadow ? PolicyOutcome.Simulated : PolicyOutcome.Applied);
                if (ack is null) { Unacknowledged.Add(command); continue; }
                foreach (PolicyCommand followUp in Engine.Acknowledge(ack, Now).Commands) queue.Enqueue(followUp);
            }
            return all.ToImmutable();
        }

        public ImmutableArray<PolicyCommand> Sample()
        {
            Wall += TimeSpan.FromSeconds(5);
            return Step(PolicyEventKind.Sample, MakeSample());
        }

        public ImmutableArray<PolicyCommand> Lifecycle() => Step(PolicyEventKind.Lifecycle);

        /// <summary>Monitor cadence: every <paramref name="interval"/> seconds a tick and then a sample, up to <paramref name="until"/>.</summary>
        public List<PolicyCommand> RunUntil(TimeSpan until, double interval = 5, bool samples = true)
        {
            var emitted = new List<PolicyCommand>();
            while (Now + Sec(interval) <= until)
            {
                Now += Sec(interval);
                emitted.AddRange(Step());
                if (samples) emitted.AddRange(Sample());
            }
            if (Now < until)
            {
                Now = until;
                emitted.AddRange(Step());
            }
            return emitted;
        }

        public SessionPolicyView View(Session session) => Engine.View().Sessions.Single(view => view.SessionId == session.Id);
        public MemoryTarget? Effective(Session session) => View(session).Effective;

        public ImmutableArray<PolicyCommand> Acknowledge(PolicyCommand command, PolicyOutcome outcome, string? type = null)
        {
            Unacknowledged.Remove(command);
            ImmutableArray<PolicyCommand> followUps = Execute(Engine.Acknowledge(new PolicyAck(command.CommandId, outcome, type), Now).Commands);
            Oracle(followUps);
            return followUps;
        }

        /// <summary>Independent safety invariants, re-derived from the facts and the published view after every transition.</summary>
        public void Oracle(ImmutableArray<PolicyCommand> emitted)
        {
            _oracleRuns++;
            PolicyEngineView view = Engine.View();
            ResourcePolicyParameters p = Engine.Parameters;
            Require(view.Counters.InvariantViolations == 0, "the engine's own validator never had to refuse a command");
            Require(Engine.History.Count <= p.HistoryCapacity, "history stays within its capacity");
            if (view.ShutDown) { Require(emitted.IsEmpty, "nothing is emitted after shutdown"); return; }
            Dictionary<Guid, Session> facts = Sessions.ToDictionary(s => s.Id);
            Require(view.Sessions.Length == Sessions.Count && view.Sessions.All(s => facts.ContainsKey(s.SessionId)),
                "the engine tracks exactly the authoritative sessions");
            bool lowForbidden = view.Mode == PolicyMode.Performance || view.Disabled || view.LockedOut || view.ApiUnsupported;
            if (Engine.Execution == PolicyExecution.Shadow)
                Require(view.Counters.Applied == 0 && view.Sessions.All(s => s.ConfirmedBy != TargetConfirmation.Applied),
                    "shadow mode never reports an applied browser change");
            foreach (SessionPolicyView session in view.Sessions)
            {
                Session fact = facts[session.SessionId];
                bool protectedVisible = fact.PoppedOut || fact.Presence == SessionPresence.Visible;
                bool running = fact.State == SessionState.Running;
                if (session.Desired == MemoryTarget.Low)
                {
                    Require(!lowForbidden, $"no Low is desired in {view.Mode} (disabled {view.Disabled}, locked {view.LockedOut})");
                    Require(running && !protectedVisible, "Low is desired only for a running background session");
                    Require(session.Identity == IdentityStatus.Verified, "Low is desired only for a verified browser identity");
                    TimeSpan dwell = view.Mode == PolicyMode.Conservative ? p.ConservativeBackgroundDwell : p.BalancedBackgroundDwell;
                    Require(session.BackgroundFor >= dwell, $"Low is desired only after the background dwell ({session.BackgroundFor} < {dwell})");
                }
                if (running && (protectedVisible || lowForbidden))
                    Require(session.Effective != MemoryTarget.Low, $"a {(protectedVisible ? "visible" : "forbidden")} session is never left at Low (reason {session.Reason})");
                if (session.Pending is PolicyCommand pending && pending.Target == MemoryTarget.Low)
                    // An in-flight Low cannot be recalled; one issued before a configuration change may stay pending only while
                    // Low is still allowed now (otherwise a safety Normal has already superseded it).
                    Require(pending.ModeEpoch <= view.ModeEpoch && !lowForbidden && !protectedVisible && running,
                        $"a pending Low is still allowed (epoch {pending.ModeEpoch}/{view.ModeEpoch}, mode {view.Mode}, visible {protectedVisible}, running {running}, reason {session.Reason}, at {Now})");
            }
            var perSession = new HashSet<Guid>();
            foreach (PolicyCommand command in emitted)
            {
                Require(perSession.Add(command.SessionId), "at most one command per session per evaluation");
                Require(facts.TryGetValue(command.SessionId, out Session? fact) && fact.Env == command.EnvironmentId && fact.State == SessionState.Running,
                    "a command targets the current generation and environment of a running session");
                if (command.Target != MemoryTarget.Low) continue;
                Require(fact!.Browser == command.Browser, "a Low targets the browser instance that was verified");
                if (view.Mode == PolicyMode.Balanced)
                    Require(view.Pressure.EpisodeActive && view.Pressure.Level == PhysicalPressureLevel.Elevated, "Balanced emits a new Low only during a sustained episode with pressure elevated now");
                if (_lastLowBySession.TryGetValue(command.SessionId, out TimeSpan previous))
                    Require(command.IssuedAt - previous >= p.SessionLowCooldown, "one Low per session per cooldown");
                if (_lastLow is TimeSpan globalLow) Require(command.IssuedAt - globalLow >= p.LowStagger, "Low writes are staggered");
                _lastLowBySession[command.SessionId] = command.IssuedAt;
                _lastLow = command.IssuedAt;
            }
        }
    }

    private static int Lows(IEnumerable<PolicyCommand> commands) => commands.Count(command => command.Target == MemoryTarget.Low);
    private static int Normals(IEnumerable<PolicyCommand> commands) => commands.Count(command => command.Target == MemoryTarget.Normal);

    /// <summary>A Conservative or Balanced harness with one background session that has been verified once at t=0.</summary>
    private static (Harness H, Session S) Single(PolicyMode mode, PhysicalPressureLevel pressure = PhysicalPressureLevel.Normal)
    {
        var h = new Harness(mode) { Pressure = pressure };
        Session s = h.Add("acct-1");
        h.Lifecycle();
        h.Sample();
        return (h, s);
    }

    // ------------------------------------------------------------------ parameters and classification

    private static void TestParameters()
    {
        ResourcePolicyParameters p = ResourcePolicyParameters.Default;
        Check(p.ConservativeBackgroundDwell == Sec(30) && p.BalancedBackgroundDwell == Sec(120) && p.PressureSustain == Sec(30) &&
              p.RecoveryHysteresis == Sec(300) && p.UnknownPressureGrace == Sec(600),
            "O2/O4: Conservative 30 s, Balanced 120 s, sustained pressure 30 s, recovery 300 s, unknown grace 600 s.");
        Check(p.PhysicalPressurePercent == 80 && p.PhysicalRecoveryPercent == 75 && p.ObservationMaxAge == Sec(16) && p.HistoryCapacity == 256,
            "Pressure at 80 % RAM load, recovery below 75 % (hysteresis band), readings stale after 16 s, history of 256.");
        bool refused(ResourcePolicyParameters bad) { try { bad.Validate(); return false; } catch (ArgumentOutOfRangeException) { return true; } }
        Check(refused(p with { PhysicalRecoveryPercent = 80 }) && refused(p with { ConservativeBackgroundDwell = TimeSpan.Zero }) &&
              refused(p with { HistoryCapacity = 1_000_000 }) && refused(p with { LowFailureBackoff = [TimeSpan.Zero] }),
            "Parameters are validated: no recovery at or above the pressure threshold, no zero dwell, no unbounded history.");
        Check(typeof(ResourcePolicyParameters).GetProperties().All(property => property.SetMethod is null || property.SetMethod.ReturnParameter
                  .GetRequiredCustomModifiers().Any(modifier => modifier.Name == "IsExternalInit")),
            "Parameters are init-only: centralized, immutable after construction, and not a user setting.");
    }

    private static void TestClassification()
    {
        ResourcePolicyParameters p = ResourcePolicyParameters.Default;
        SystemMemoryInfo Info(int load, double commit = 0.5, bool signal = false, bool physical = true, bool signalAvailable = true) =>
            new(16L << 30, 8L << 30, (long)(commit * (40L << 30)), 40L << 30, load, signal, physical, true, signalAvailable);
        Check(PolicyObservations.Classify(Info(50, commit: 0.95), p) == (PhysicalPressureLevel.Normal, true),
            "O3: 95 % commit with 50 % RAM load is physically Normal with a separate commit warning.");
        Check(PolicyObservations.Classify(Info(79), p).Physical == PhysicalPressureLevel.Band &&
              PolicyObservations.Classify(Info(75), p).Physical == PhysicalPressureLevel.Band &&
              PolicyObservations.Classify(Info(74), p).Physical == PhysicalPressureLevel.Normal &&
              PolicyObservations.Classify(Info(80), p).Physical == PhysicalPressureLevel.Elevated,
            "RAM load 80 % is Elevated, 75-79 % is the hysteresis band, below 75 % is confirmed Normal.");
        Check(PolicyObservations.Classify(Info(30, signal: true), p).Physical == PhysicalPressureLevel.Elevated &&
              PolicyObservations.Classify(Info(30, signal: true, physical: false), p).Physical == PhysicalPressureLevel.Elevated &&
              PolicyObservations.Classify(Info(30, signal: true, signalAvailable: false), p).Physical == PhysicalPressureLevel.Normal,
            "Windows' low-memory notification is physical pressure on its own; an unavailable notification is ignored.");
        Check(PolicyObservations.Classify(null, p).Physical == PhysicalPressureLevel.Unknown &&
              PolicyObservations.Classify(Info(50, physical: false), p).Physical == PhysicalPressureLevel.Unknown &&
              PolicyObservations.Classify(Info(140), p).Physical == PhysicalPressureLevel.Unknown,
            "No reading, a reading without physical telemetry, or an impossible load is Unknown, never Normal.");
    }

    // ------------------------------------------------------------------ exact timing boundaries

    private static void TestConservativeDwellBoundary()
    {
        var (h, s) = Single(PolicyMode.Conservative);
        h.RunUntil(Sec(25));
        h.Now = Sec(29.999);
        Check(Lows(h.Step()) == 0 && h.Effective(s) == MemoryTarget.Normal && h.View(s).Reason == PolicyReason.DwellPending,
            "Conservative: no Low at 29.999 s in the background (DwellPending).");
        h.Now = Sec(30);
        ImmutableArray<PolicyCommand> at30 = h.Step();
        Check(Lows(at30) == 1 && at30[0].Reason == PolicyReason.BackgroundDwellElapsed && h.Effective(s) == MemoryTarget.Low &&
              h.View(s).ConfirmedBy == TargetConfirmation.Simulated,
            "Conservative: a simulated Low at exactly 30 s, confirmed as Simulated (never Applied).");
        Check(h.Engine.View().Pressure.Level == PhysicalPressureLevel.Normal, "Conservative acted without any memory pressure (by design).");
    }

    private static void TestBalancedDwellBoundary()
    {
        var (h, s) = Single(PolicyMode.Balanced, PhysicalPressureLevel.Elevated);
        h.RunUntil(Sec(115));
        Check(h.Engine.View().Pressure.EpisodeActive && Lows(h.Commands) == 0, "Balanced: a sustained episode is active, but the session waits for its dwell.");
        h.Now = Sec(119.999);
        Check(Lows(h.Step()) == 0 && h.View(s).Reason == PolicyReason.DwellPending, "Balanced: no Low at 119.999 s in the background.");
        h.Now = Sec(120);
        ImmutableArray<PolicyCommand> at120 = h.Step();
        Check(Lows(at120) == 1 && at120[0].Reason == PolicyReason.SustainedPhysicalPressure, "Balanced: Low at exactly 120 s in the background under sustained pressure.");
    }

    private static void TestSustainedPressureBoundary()
    {
        var (h, s) = Single(PolicyMode.Balanced);
        h.RunUntil(Sec(195));
        Check(Lows(h.Commands) == 0 && h.View(s).Reason == PolicyReason.PressureNotSustained,
            "Balanced: a background session past its dwell gets nothing while pressure is normal.");
        h.Pressure = PhysicalPressureLevel.Elevated;
        h.Now = Sec(200);
        h.Sample();                                   // first Elevated reading at 200 s
        h.RunUntil(Sec(225));
        h.Now = Sec(229.999);
        Check(Lows(h.Step()) == 0 && !h.Engine.View().Pressure.EpisodeActive, "Balanced: no Low 29.999 s after pressure began.");
        h.Now = Sec(230);
        ImmutableArray<PolicyCommand> at230 = h.Step();
        Check(h.Engine.View().Pressure.EpisodeActive && Lows(at230) == 1, "Balanced: the episode starts and Low follows at exactly 30 s of sustained pressure.");
    }

    /// <summary>Balanced session at Low from a sustained episode starting at 0 s (Low at 120 s). Returns at 120 s.</summary>
    private static (Harness H, Session S) BalancedAtLow(Harness? existing = null)
    {
        var (h, s) = Single(PolicyMode.Balanced, PhysicalPressureLevel.Elevated);
        h.RunUntil(Sec(120));
        Require(h.Effective(s) == MemoryTarget.Low, "fixture: Balanced session at Low");
        return (h, s);
    }

    private static void TestRecoveryBoundary()
    {
        var (h, s) = BalancedAtLow();
        h.Pressure = PhysicalPressureLevel.Normal;
        h.Now = Sec(300);
        h.Sample();                                   // first confirmed-Normal reading at 300 s
        h.RunUntil(Sec(595));
        h.Now = Sec(599.999);
        Check(Normals(h.Step()) == 0 && h.Effective(s) == MemoryTarget.Low, "Balanced: Low is kept 299.999 s into normal pressure.");
        h.Now = Sec(600);
        ImmutableArray<PolicyCommand> at600 = h.Step();
        Check(Normals(at600) == 1 && at600[0].Reason == PolicyReason.PressureRecovered && !at600[0].Safety,
            "Balanced: an ordinary restoration to Normal at exactly 300 s of confirmed normal pressure (PressureRecovered).");
    }

    private static void TestUnknownGraceBoundary()
    {
        var (h, s) = BalancedAtLow();
        h.RunUntil(Sec(145));                         // fresh Elevated readings up to 145 s
        h.Pressure = PhysicalPressureLevel.Unknown;
        h.Now = Sec(150);
        h.Sample();                                   // unknown from 150 s
        h.RunUntil(Sec(745));
        h.Now = Sec(749.999);
        Check(Normals(h.Step()) == 0 && h.Effective(s) == MemoryTarget.Low && h.Engine.View().Pressure.EpisodeActive,
            "O4: an existing Balanced Low is kept 599.999 s into continuously unknown pressure.");
        h.Now = Sec(750);
        ImmutableArray<PolicyCommand> at750 = h.Step();
        Check(Normals(at750) == 1 && at750[0].Reason == PolicyReason.UnknownPressureGraceExpired,
            "O4: restored to Normal at exactly 600 s of unknown pressure (UnknownPressureGraceExpired).");
    }

    private static void TestStaleGraceBoundary()
    {
        var (h, s) = BalancedAtLow();
        // The monitor keeps ticking but no snapshot arrives after 120 s: the last reading becomes stale at 136 s.
        h.RunUntil(Sec(730), samples: false);
        h.Now = Sec(735.999);
        Check(Normals(h.Step()) == 0 && h.Engine.View().Pressure.UnknownFor == Sec(599.999),
            "Stale readings: unknown counts from the moment the last reading became stale (120 s + 16 s), not when noticed.");
        h.Now = Sec(736);
        Check(Normals(h.Step()) == 1 && h.Effective(s) == MemoryTarget.Normal, "Stale readings: Low is restored at exactly 600 s after they became stale.");
    }

    private static void TestUnknownBlocksNewLow()
    {
        var h = new Harness(PolicyMode.Balanced) { Pressure = PhysicalPressureLevel.Elevated };
        Session early = h.Add("acct-early");
        h.Lifecycle();
        h.Sample();
        h.RunUntil(Sec(120));
        Check(h.Effective(early) == MemoryTarget.Low, "Balanced: the early session is at Low under sustained pressure.");
        Session late = h.Add("acct-late");
        h.Lifecycle();
        h.Sample();
        h.Pressure = PhysicalPressureLevel.Unknown;
        h.RunUntil(Sec(400));
        Check(h.Effective(late) == MemoryTarget.Normal && h.View(late).Reason == PolicyReason.PressureUnknown && h.Effective(early) == MemoryTarget.Low,
            "O4: unknown pressure gives no new Low (even past the dwell) while the existing Low is kept within its grace.");
        h.Pressure = PhysicalPressureLevel.Band;
        h.RunUntil(Sec(420));
        Check(h.Effective(late) == MemoryTarget.Normal && h.Engine.View().Pressure.EpisodeActive,
            "A reading between the thresholds keeps the episode but does not re-arm it for new Lows until pressure is elevated again.");
        h.Pressure = PhysicalPressureLevel.Elevated;
        h.RunUntil(Sec(440));
        Check(h.Effective(late) == MemoryTarget.Low, "Once pressure is known and elevated again, the late session gets its Low (the episode never ended).");
    }

    private static void TestOverridesDuringUnknownGrace()
    {
        foreach (string trigger in new[] { "visible", "disable", "performance", "browser", "popout" })
        {
            var (h, s) = BalancedAtLow();
            h.Pressure = PhysicalPressureLevel.Unknown;
            h.RunUntil(Sec(200));
            ImmutableArray<PolicyCommand> emitted;
            switch (trigger)
            {
                case "visible": s.Presence = SessionPresence.Visible; emitted = h.Lifecycle(); break;
                case "popout": s.PoppedOut = true; emitted = h.Lifecycle(); break;
                case "disable": h.Disabled = true; emitted = h.Step(PolicyEventKind.Configuration); break;
                case "performance": h.Mode = PolicyMode.Performance; emitted = h.Step(PolicyEventKind.Configuration); break;
                default: h.NewBrowser(s); emitted = h.Sample(); break;
            }
            bool overridden = trigger == "browser"
                ? emitted.IsEmpty && h.Effective(s) == MemoryTarget.Normal && h.View(s).ConfirmedBy == TargetConfirmation.RuntimeDefault
                : Normals(emitted) == 1 && emitted[0].Safety && h.Effective(s) == MemoryTarget.Normal;
            Check(overridden, $"O4: '{trigger}' overrides the unknown-pressure grace immediately (well before 600 s).");
        }
    }

    private static void TestCommitOnlyPressure()
    {
        var (h, s) = Single(PolicyMode.Balanced);
        h.Commit = true;
        h.RunUntil(Sec(900));
        Check(Lows(h.Commands) == 0 && h.View(s).Reason == PolicyReason.CommitOnlyPressure && h.Engine.View().Pressure.CommitWarning,
            "O3: 15 minutes of commit-only pressure produce a diagnostic warning and never a Low.");
    }

    private static void TestPressureOscillation()
    {
        var (h, _) = Single(PolicyMode.Balanced);
        h.RunUntil(Sec(130));
        for (int index = 0; index < 120; index++)
        {
            h.Pressure = index % 2 == 0 ? PhysicalPressureLevel.Elevated : PhysicalPressureLevel.Band;
            h.RunUntil(h.Now + Sec(5));
        }
        Check(Lows(h.Commands) == 0 && !h.Engine.View().Pressure.EpisodeActive, "Elevated ↔ between-thresholds every sample for 10 min never sustains an episode.");
        for (int index = 0; index < 120; index++)
        {
            h.Pressure = index % 2 == 0 ? PhysicalPressureLevel.Elevated : PhysicalPressureLevel.Normal;
            h.RunUntil(h.Now + Sec(5));
        }
        Check(Lows(h.Commands) == 0, "Elevated ↔ Normal every sample for 10 min never sustains an episode.");

        var (low, s) = BalancedAtLow();
        for (int index = 0; index < 240; index++)
        {
            low.Pressure = index % 2 == 0 ? PhysicalPressureLevel.Normal : PhysicalPressureLevel.Elevated;
            low.RunUntil(low.Now + Sec(5));
        }
        Check(low.Commands.Count == 1 && low.Effective(s) == MemoryTarget.Low,
            "During an episode, 20 minutes of Normal ↔ Elevated readings never complete recovery: one Low, no Low/Normal oscillation.");
        low.Pressure = PhysicalPressureLevel.Normal;
        low.RunUntil(low.Now + Sec(310));
        int restored = low.Commands.Count;
        low.Pressure = PhysicalPressureLevel.Elevated;
        low.RunUntil(low.Now + Sec(25));
        Check(restored == 2 && low.Commands.Count == 2, "After recovery, new pressure must again be sustained for 30 s before any new Low.");

        var (band, b) = BalancedAtLow();
        band.Pressure = PhysicalPressureLevel.Normal;
        band.RunUntil(Sec(400));                       // 280 s of confirmed-Normal readings (from 120 s)
        band.Pressure = PhysicalPressureLevel.Band;
        band.RunUntil(Sec(405));                       // one reading between the thresholds
        band.Pressure = PhysicalPressureLevel.Normal;
        band.RunUntil(Sec(700));
        Check(band.Effective(b) == MemoryTarget.Low && band.Engine.View().Pressure.EpisodeActive,
            "Hysteresis: one reading between 75 and 79 % restarts the 300 s recovery run (no restore 295 s after it).");
        band.RunUntil(Sec(715));
        Check(band.Effective(b) == MemoryTarget.Normal && band.Commands.Last().Reason == PolicyReason.PressureRecovered,
            "Hysteresis: Normal returns once 300 s of confirmed-Normal readings follow the band reading.");
    }

    // ------------------------------------------------------------------ visibility

    private static void TestVisibleProtectionAndCooldown()
    {
        var h = new Harness(PolicyMode.Conservative);
        Session visible = h.Add("acct-visible", SessionPresence.Visible);
        Session hidden = h.Add("acct-hidden");
        h.Lifecycle();
        h.Sample();
        h.RunUntil(Sec(600));
        Check(h.Commands.All(command => command.SessionId != visible.Id) && h.Effective(visible) == MemoryTarget.Normal,
            "A visible session is never proposed for Low in 10 minutes of Conservative.");
        Check(h.Effective(hidden) == MemoryTarget.Low, "The background session beside it is at Low.");
        hidden.Presence = SessionPresence.Visible;
        h.Now += Sec(1);
        ImmutableArray<PolicyCommand> shown = h.Lifecycle();
        Check(shown.Length == 1 && shown[0].Target == MemoryTarget.Normal && shown[0].Safety && shown[0].Reason == PolicyReason.SessionVisible,
            "Becoming visible restores Normal in the same evaluation (a lifecycle event, not the next 5 s snapshot).");
        hidden.Presence = SessionPresence.Background;
        h.Lifecycle();
        h.RunUntil(h.Now + Sec(30));
        hidden.Presence = SessionPresence.Visible;
        h.Now += Sec(1);
        ImmutableArray<PolicyCommand> again = h.Lifecycle();
        Check(Normals(again) == 1 && again[0].Safety, "Within the per-session Low cooldown, showing the session still restores Normal at once (safety is never cooled down).");
        Session a = h.Add("acct-a"), b = h.Add("acct-b");
        foreach (Session session in h.Sessions) session.Presence = SessionPresence.Background;
        h.Lifecycle();
        h.Sample();
        h.RunUntil(h.Now + Sec(120));
        foreach (Session session in h.Sessions) session.Presence = SessionPresence.Visible;
        h.Now += Sec(1);
        ImmutableArray<PolicyCommand> all = h.Lifecycle();
        Check(Normals(all) == h.Sessions.Count && all.All(command => command.Safety),
            "When every session becomes visible at once, every Normal is emitted in that same evaluation (safety restorations are never staggered).");
    }

    private static void TestMinimizedApplication()
    {
        List<PolicyCommand> Run(bool minimized)
        {
            var h = new Harness(PolicyMode.Conservative, random: new Random(7));
            h.Add("acct-v", SessionPresence.Visible);
            h.Add("acct-b");
            h.Lifecycle();
            h.Sample();
            for (int index = 0; index < 60; index++)
            {
                h.Minimized = minimized && index % 3 != 0;
                h.RunUntil(h.Now + Sec(5));
            }
            Require(h.Engine.View().Sessions.First().Effective == MemoryTarget.Normal, "visible stays Normal while minimized");
            return h.Commands;
        }
        List<PolicyCommand> normal = Run(false), minimized = Run(true);
        Check(normal.SequenceEqual(minimized) && normal.All(command => command.ProfileId == "acct-b"),
            "D5/O8: minimizing DRIFTR changes no decision: identical commands, and visible sessions are never optimized.");
    }

    private static void TestMinimizedPopOut()
    {
        var h = new Harness(PolicyMode.Conservative);
        Session pop = h.Add("acct-pop");
        pop.PoppedOut = true;
        pop.Presence = SessionPresence.Visible;
        Session odd = h.Add("acct-odd");
        odd.PoppedOut = true;               // belt and braces: a pop-out reported as Background is still protected
        h.Lifecycle();
        h.Sample();
        h.Minimized = true;                 // the main window and the pop-out minimized
        h.RunUntil(Sec(900));
        Check(h.Commands.Count == 0 && h.View(pop).Reason == PolicyReason.PoppedOut && h.View(odd).Reason == PolicyReason.PoppedOut,
            "O8: pop-out sessions are protected as visible for 15 minutes, minimized or not, even if presence says Background.");
        var (h2, s) = Single(PolicyMode.Conservative);
        h2.RunUntil(Sec(60));
        s.PoppedOut = true;
        ImmutableArray<PolicyCommand> popped = h2.Lifecycle();
        Check(Normals(popped) == 1 && popped[0].Reason == PolicyReason.PoppedOut && popped[0].Safety, "Popping out a Low session restores Normal immediately.");
    }

    // ------------------------------------------------------------------ modes and override

    private static void TestModeTransitions()
    {
        // From Conservative at Low.
        var (h, s) = Single(PolicyMode.Conservative);
        h.RunUntil(Sec(60));
        long epoch = h.Engine.ModeEpoch;
        h.Mode = PolicyMode.Performance;
        ImmutableArray<PolicyCommand> toPerformance = h.Step(PolicyEventKind.Configuration);
        Check(Normals(toPerformance) == 1 && toPerformance[0].Reason == PolicyReason.ModePerformance && toPerformance[0].Safety &&
              h.Engine.ModeEpoch == epoch + 1, "Conservative → Performance: immediate Normal (ModePerformance) and a new mode epoch.");
        Check(h.Step(PolicyEventKind.Configuration).IsEmpty && h.RunUntil(Sec(900)).Count == 0, "Performance: repeated identical inputs and 14 more minutes produce nothing.");
        h.Mode = PolicyMode.Conservative;
        Check(Lows(h.Step(PolicyEventKind.Configuration)) == 1, "Performance → Conservative: a long-background session gets Low at once (dwell already met).");
        h.Mode = PolicyMode.Balanced;
        ImmutableArray<PolicyCommand> toBalanced = h.Step(PolicyEventKind.Configuration);
        Check(Normals(toBalanced) == 1 && toBalanced[0].Reason == PolicyReason.ModeRuleNoLongerHolds && !toBalanced[0].Safety,
            "Conservative → Balanced without pressure: an ordinary restoration (ModeRuleNoLongerHolds).");
        Check(h.RunUntil(h.Now + Sec(600)).Count == 0, "Performance → Balanced (and Balanced idle): nothing without sustained pressure.");

        // Conservative → Balanced during an episode keeps Low; Balanced → Conservative keeps Low.
        var (b, bs) = BalancedAtLow();
        b.Mode = PolicyMode.Conservative;
        Check(b.Step(PolicyEventKind.Configuration).IsEmpty && b.Effective(bs) == MemoryTarget.Low, "Balanced → Conservative: Low is kept, no command.");
        b.Mode = PolicyMode.Balanced;
        Check(b.Step(PolicyEventKind.Configuration).IsEmpty && b.Effective(bs) == MemoryTarget.Low, "Conservative → Balanced during an episode: Low is kept.");
        b.Mode = PolicyMode.Performance;
        ImmutableArray<PolicyCommand> off = b.Step(PolicyEventKind.Configuration);
        Check(Normals(off) == 1 && off[0].Safety, "Balanced → Performance: immediate Normal.");
        b.Mode = PolicyMode.Balanced;
        Check(b.Step(PolicyEventKind.Configuration).IsEmpty && b.View(bs).Reason == PolicyReason.CooldownActive,
            "Performance → Balanced during an episode: no immediate Low back (per-session cooldown, no oscillation).");
        List<PolicyCommand> again = b.RunUntil(Sec(180));
        Check(Lows(again) == 1 && again.Single().IssuedAt == Sec(180) && b.Effective(bs) == MemoryTarget.Low,
            "Performance → Balanced during an episode: Low again exactly when the 60 s per-session cooldown has passed.");
    }

    private static void TestSafetyAndOrdinaryInOneEvaluation()
    {
        var h = new Harness(PolicyMode.Conservative);
        Session a = h.Add("acct-1"), b = h.Add("acct-2");
        h.Lifecycle();
        h.Sample();
        h.RunUntil(Sec(100));
        Require(h.Effective(a) == MemoryTarget.Low && h.Effective(b) == MemoryTarget.Low, "fixture: both sessions at Low");
        b.Presence = SessionPresence.Visible;        // shown in the same evaluation as the mode change
        h.Mode = PolicyMode.Balanced;
        ImmutableArray<PolicyCommand> both = h.Step(PolicyEventKind.Configuration);
        Check(both.Length == 2 && both.Single(command => command.SessionId == a.Id) is { Safety: false, Reason: PolicyReason.ModeRuleNoLongerHolds } &&
              both.Single(command => command.SessionId == b.Id) is { Safety: true, Reason: PolicyReason.SessionVisible },
            "An ordinary restore never delays a safety restore in the same evaluation (the ordinary stagger applies to ordinary restores only).");
    }

    private static void TestDisableOverride()
    {
        var h = new Harness(PolicyMode.Conservative);
        Session a = h.Add("acct-a"), b = h.Add("acct-b");
        h.Lifecycle();
        h.Sample();
        h.RunUntil(Sec(60));
        Check(h.Effective(a) == MemoryTarget.Low && h.Effective(b) == MemoryTarget.Low, "Both background sessions are at Low before the override.");
        long epochBefore = h.Engine.ModeEpoch;
        h.Disabled = true;
        ImmutableArray<PolicyCommand> disabled = h.Step(PolicyEventKind.Configuration);
        Check(Normals(disabled) == 2 && disabled.All(command => command.Safety && command.Reason == PolicyReason.OptimizationDisabled),
            "O7: disabling optimization restores every Low session to Normal at once.");
        Check(h.Engine.ModeEpoch == epochBefore + 1 && disabled.All(command => command.ModeEpoch == epochBefore + 1),
            "O7: disabling advances the mode epoch, so a Low issued before it is refused by the future adapter at write time.");
        Check(h.RunUntil(Sec(600)).Count == 0, "O7: while disabled, nothing is proposed.");
        h.Disabled = false;
        h.Step(PolicyEventKind.Configuration);
        Check(h.Engine.ModeEpoch == epochBefore + 2, "O7: re-enabling advances the mode epoch again.");
        h.Disabled = false;
        h.Step(PolicyEventKind.Configuration);
        h.RunUntil(h.Now + Sec(10));
        Check(h.Effective(a) == MemoryTarget.Low && h.Effective(b) == MemoryTarget.Low, "Re-enabling resumes the mode (staggered).");
    }

    // ------------------------------------------------------------------ measurements, samples and clocks

    private static void TestMissingMeasurements()
    {
        var h = new Harness(PolicyMode.Conservative) { Pressure = PhysicalPressureLevel.Unknown };
        Session s = h.Add("acct-1");
        s.Reported = false;
        h.Lifecycle();
        h.RunUntil(Sec(120));
        Check(h.Commands.Count == 0 && h.View(s).Reason == PolicyReason.IdentityUnverified,
            "Conservative needs no pressure but does need a verified browser identity: no snapshot of this generation, no Low.");
        s.Reported = true;
        h.RunUntil(Sec(130));
        Check(h.Effective(s) == MemoryTarget.Low, "Once a current snapshot verifies the browser, Conservative acts while pressure is still Unknown.");
        s.Browser = null;                   // the browser row was unreadable in later snapshots
        h.RunUntil(Sec(300));
        Check(h.Effective(s) == MemoryTarget.Low && h.Commands.Count == 1,
            "An unreadable browser row (not a contradiction) keeps an existing Low and causes no churn.");
    }

    private static void TestDuplicateAndOutOfOrderSamples()
    {
        var (h, s) = Single(PolicyMode.Balanced);
        h.RunUntil(Sec(150));
        PolicySample normal = h.MakeSample();
        h.Pressure = PhysicalPressureLevel.Elevated;
        h.Now += Sec(5);
        h.Sample();
        DateTimeOffset elevatedAt = h.Wall;
        for (int index = 0; index < 10; index++)
        {
            h.Now += Sec(5);
            h.Step(PolicyEventKind.Sample, h.MakeSample(elevatedAt));   // the same snapshot again
        }
        Check(h.Engine.View().Counters.DuplicateSamples == 10 && !h.Engine.View().Pressure.EpisodeActive && h.Commands.Count == 0,
            "Ten duplicates of one Elevated snapshot are counted and ignored: they never sustain pressure on their own.");
        var (o, os) = Single(PolicyMode.Balanced, PhysicalPressureLevel.Normal);
        o.RunUntil(Sec(150));
        DateTimeOffset current = o.Wall;
        o.Pressure = PhysicalPressureLevel.Elevated;
        for (int index = 1; index <= 2; index++)
        {
            o.Now += Sec(5);
            o.Step(PolicyEventKind.Sample, o.MakeSample(current - TimeSpan.FromSeconds(index)));
        }
        Check(o.Engine.View().Counters.OutOfOrderSamples == 2 && o.Engine.View().Pressure.Level == PhysicalPressureLevel.Normal,
            "Older snapshots are ignored (counted): the pressure state is unchanged.");
        o.Now += Sec(5);
        o.Step(PolicyEventKind.Sample, o.MakeSample(current - TimeSpan.FromSeconds(3)));
        Check(o.Engine.History.Any(record => record.Reason == PolicyReason.ClockDiscontinuity) && o.Engine.View().Pressure.Level == PhysicalPressureLevel.Elevated &&
              !o.Engine.View().Pressure.EpisodeActive,
            "Three consecutive older snapshots are a wall-clock step back: accepted, with the evidence restarted (no instant episode).");
    }

    private static void TestClockDiscontinuities()
    {
        var (h, s) = Single(PolicyMode.Conservative);
        h.RunUntil(Sec(25));
        h.Now = Sec(10);                     // a monotonic clock must never go back; the engine stands still instead
        Check(h.Step().IsEmpty && h.Engine.View().Counters.ClockRegressions == 1 && h.Engine.View().Now == Sec(25),
            "A monotonic clock regression is counted and time stands still: nothing becomes due early.");
        h.Now = Sec(29);
        Check(h.Step().IsEmpty, "After a regression the dwell still ends at 30 s, not earlier.");
        var (w, ws) = Single(PolicyMode.Conservative);
        w.Wall += TimeSpan.FromHours(5);     // the wall clock jumps forward by hours
        w.RunUntil(Sec(25));
        Check(w.Commands.Count == 0, "A wall-clock jump forward of 5 hours does not shorten the 30 s dwell (dwell is monotonic).");
    }

    private static void TestLayoutsAndConcurrentChanges()
    {
        var h = new Harness(PolicyMode.Conservative);
        Session[] s = Enumerable.Range(1, 4).Select(index => h.Add($"acct-{index}", SessionPresence.Visible)).ToArray();
        h.Lifecycle();
        h.Sample();
        void Layout(params bool[] visible)
        {
            // A layout pass updates presence one session at a time; the engine evaluates after each change.
            for (int index = 0; index < s.Length; index++)
            {
                s[index].Presence = visible[index] ? SessionPresence.Visible : SessionPresence.Background;
                h.Lifecycle();
            }
        }
        foreach ((string name, bool[] visible) in new[] { ("QUAD", new[] { true, true, true, true }), ("THREE", new[] { true, true, true, false }),
                     ("DUO", new[] { true, true, false, false }), ("SOLO", new[] { true, false, false, false }) })
        {
            Layout(visible);
            h.RunUntil(h.Now + Sec(60));
            int background = visible.Count(v => !v);
            Check(Enumerable.Range(0, 4).All(index => h.Effective(s[index]) == (visible[index] ? MemoryTarget.Normal : MemoryTarget.Low)),
                $"{name}: the {background} background session(s) are at Low after the dwell, visible ones stay Normal.");
        }
        Layout(false, false, false, true);    // a THREE/SOLO selection that hides position 1 and shows position 4
        Check(h.Effective(s[3]) == MemoryTarget.Normal && h.Effective(s[0]) == MemoryTarget.Normal || h.View(s[0]).Reason != PolicyReason.SessionVisible,
            "Visibility comes from authoritative presence, never from a slot index (position 4 shown, position 1 hidden).");
        h.RunUntil(h.Now + Sec(60));
        Check(h.Effective(s[3]) == MemoryTarget.Normal && h.Effective(s[0]) == MemoryTarget.Low, "After the dwell, the hidden position 1 is at Low and the shown position 4 is Normal.");
        int before = h.Commands.Count;
        for (int pass = 0; pass < 20; pass++) { Layout(true, true, true, true); Layout(false, false, false, false); h.Now += Sec(0.25); }
        Layout(true, true, true, true);
        Check(Lows(h.Commands.Skip(before)) == 0 && h.Sessions.All(session => h.Effective(session) == MemoryTarget.Normal),
            "Twenty rapid layout changes within 5 s never produce a Low (each hide restarts the dwell) and end with every visible session at Normal.");
        // Experimental 16-position grid: 12 shown, 4 in the background.
        var g = new Harness(PolicyMode.Conservative);
        Session[] grid = Enumerable.Range(1, 16).Select(index => g.Add($"acct-{index:00}", index <= 12 ? SessionPresence.Visible : SessionPresence.Background)).ToArray();
        g.Lifecycle();
        g.Sample();
        g.RunUntil(Sec(90));
        Check(grid.Take(12).All(session => g.Effective(session) == MemoryTarget.Normal) && grid.Skip(12).All(session => g.Effective(session) == MemoryTarget.Low),
            "Experimental grid (16 positions, 12 shown): exactly the 4 background sessions are at Low.");
    }

    // ------------------------------------------------------------------ generations and browsers

    private static void TestSessionReplacementAndRetry()
    {
        var h = new Harness(PolicyMode.Conservative, PolicyExecution.Adapter);
        Session s = h.Add("acct-1");
        h.Lifecycle();
        h.Sample();
        h.Adapter = _ => null;               // acknowledgements arrive later
        h.RunUntil(Sec(30));
        PolicyCommand pending = h.Unacknowledged.Single();
        Guid oldId = s.Id;
        // Retry: the same profile, a new session generation and a new environment, while the Low is still pending.
        s.Id = h.NewGuid();
        s.Env = h.NewGuid();
        h.NewBrowser(s);
        h.Lifecycle();
        h.Acknowledge(pending, PolicyOutcome.Applied);
        SessionPolicyView replaced = h.View(s);
        Check(replaced.SessionId != oldId && replaced.Effective == MemoryTarget.Normal && replaced.ConfirmedBy == TargetConfirmation.RuntimeDefault &&
              h.Engine.View().Counters.IgnoredAcks == 1,
            "Retry during a pending Low: the old generation is retired, its late acknowledgement is ignored, and the new generation starts at Normal.");
        Check(h.Engine.History.Any(record => record.Reason == PolicyReason.GenerationReplaced), "The replacement is recorded (GenerationReplaced).");
        h.Adapter = null;
        int before = h.Commands.Count;
        Check(h.RunUntil(Sec(55)).Count == 0 && h.Commands.Count == before && h.Effective(s) == MemoryTarget.Normal &&
              h.View(s).Reason == PolicyReason.DwellPending,
            "The new generation waits for its own dwell from the replacement (no command reuses the old identity).");
        List<PolicyCommand> own = h.RunUntil(Sec(75));
        Check(own.Count == 1 && own[0].IssuedAt == Sec(60) && own[0].SessionId == s.Id && own[0].EnvironmentId == s.Env && own[0].Browser == s.Browser &&
              h.Effective(s) == MemoryTarget.Low,
            "After its own dwell (30 s after the replacement), the new generation's Low targets its own environment and browser.");
    }

    private static void TestBrowserLossAndReplacement()
    {
        var (h, s) = Single(PolicyMode.Conservative);
        h.RunUntil(Sec(60));
        s.State = SessionState.Faulted;
        Check(h.Lifecycle().IsEmpty && h.View(s).Reason == PolicyReason.BrowserLost && h.View(s).Effective == MemoryTarget.Normal,
            "A faulted session gets no command (its browser exited); its Low is dropped, not 'restored'.");
        s.State = SessionState.Running;
        h.NewBrowser(s);
        h.Lifecycle();
        Check(h.View(s).Identity == IdentityStatus.Unverified || h.View(s).Reason == PolicyReason.IdentityUnverified,
            "After recovery the new browser instance must be verified again before any Low.");
        h.RunUntil(Sec(95));
        Check(h.Effective(s) == MemoryTarget.Low && h.Commands.Last().Browser == s.Browser, "Recovered: Low again only after a new dwell, on the new browser instance.");
        h.NewBrowser(s);                     // the same generation reports another browser instance
        h.RunUntil(Sec(100));
        Check(h.View(s).ConfirmedBy == TargetConfirmation.RuntimeDefault && h.Engine.History.Any(record => record.Reason == PolicyReason.BrowserReplaced),
            "A different browser instance in the same generation resets the state to the runtime default (BrowserReplaced).");
    }

    private static void TestStoppingAndShutdown()
    {
        var (h, s) = Single(PolicyMode.Conservative);
        h.RunUntil(Sec(60));
        s.State = SessionState.Stopping;
        Check(h.Lifecycle().IsEmpty && h.View(s).Reason == PolicyReason.NotRunning, "A stopping session gets no command.");
        h.Sessions.Remove(s);
        Check(h.Lifecycle().IsEmpty && h.Engine.TrackedSessions == 0 && h.Engine.History.Last().Reason == PolicyReason.SessionEnded,
            "A stopped session is retired (SessionEnded): the policy keeps no state for it.");
        var (d, ds) = Single(PolicyMode.Conservative);
        d.Adapter = _ => null;
        d.RunUntil(Sec(30));
        PolicyCommand pending = d.Unacknowledged.Single();
        d.Step(PolicyEventKind.Shutdown);
        d.Acknowledge(pending, PolicyOutcome.Simulated);
        d.Mode = PolicyMode.Performance;
        Check(d.Engine.IsShutDown && d.Step(PolicyEventKind.Configuration).IsEmpty && d.Engine.View().Counters.IgnoredAcks == 1,
            "Shutdown during processing: nothing is emitted or restored afterwards, and the in-flight acknowledgement is ignored.");
    }

    private static void TestPendingActionsAndOutOfOrderAcks()
    {
        var (h, s) = Single(PolicyMode.Conservative);
        h.Adapter = _ => null;
        h.RunUntil(Sec(30));
        PolicyCommand low = h.Unacknowledged.Single();
        h.Mode = PolicyMode.Performance;
        ImmutableArray<PolicyCommand> restore = h.Step(PolicyEventKind.Configuration);
        Check(Normals(restore) == 1 && restore[0].ModeEpoch > low.ModeEpoch, "A mode change while a Low is pending supersedes it at once with Normal (new epoch).");
        h.Acknowledge(restore[0], PolicyOutcome.Simulated);
        h.Acknowledge(low, PolicyOutcome.Simulated);           // the older acknowledgement arrives last
        Check(h.Effective(s) == MemoryTarget.Normal && h.Engine.View().Counters.IgnoredAcks == 1,
            "Out-of-order acknowledgements: the superseded Low's late result is ignored; the session stays Normal.");
        h.Acknowledge(low with { CommandId = 999_999 }, PolicyOutcome.Simulated);
        Check(h.Engine.View().Counters.IgnoredAcks == 2, "An acknowledgement for an unknown command is ignored and counted.");

        var two = new Harness(PolicyMode.Conservative, PolicyExecution.Adapter);
        Session first = two.Add("acct-1"), second = two.Add("acct-2");
        two.Lifecycle();
        two.Sample();
        two.Adapter = _ => null;
        two.RunUntil(Sec(35));
        PolicyCommand lowA = two.View(first).Pending!, lowB = two.View(second).Pending!;
        Check(two.Unacknowledged.Count == 2 && lowA.Target == MemoryTarget.Low && lowB.Target == MemoryTarget.Low, "Two Lows are pending at once (staggered 5 s apart).");
        two.Acknowledge(lowA with { CommandId = 999_999 }, PolicyOutcome.Applied);
        Check(two.View(first).Pending == lowA && two.View(second).Pending == lowB && two.View(first).Confirmed == MemoryTarget.Normal &&
              two.Engine.View().Counters.IgnoredAcks == 1,
            "With commands pending, an unknown acknowledgement resolves nothing: both stay pending and neither is confirmed.");
        two.Acknowledge(lowB, PolicyOutcome.Applied);
        Check(two.View(second).Confirmed == MemoryTarget.Low && two.View(second).Pending is null && two.View(first).Pending == lowA,
            "An acknowledgement resolves exactly the command it names, never another session's pending command.");
    }

    // ------------------------------------------------------------------ failures

    private static void TestLowFailureBackoffAndLockout()
    {
        var p = ResourcePolicyParameters.Default with { LockoutFailures = 10 };
        var h = new Harness(PolicyMode.Conservative, PolicyExecution.Adapter, p);
        Session s = h.Add("acct-1");
        h.Lifecycle();
        h.Sample();
        h.Adapter = command => new PolicyAck(command.CommandId, PolicyOutcome.Failed, "COMException");
        h.RunUntil(Sec(30));
        Check(h.Commands.Count == 1 && h.View(s).Failures == 1 && h.View(s).Effective == MemoryTarget.Normal,
            "A failed Low leaves the session at Normal (nothing else is attempted: no reload, suspension or termination).");
        h.RunUntil(Sec(85));
        Check(h.Commands.Count == 1 && h.View(s).Reason == PolicyReason.FailureBackoff, "After the first failure Low waits 60 s.");
        h.RunUntil(Sec(90));
        Check(h.Commands.Count == 2, "Low is retried exactly when the 60 s back-off ends.");
        h.RunUntil(Sec(385));
        Check(h.Commands.Count == 2, "After the second failure Low waits 5 minutes.");
        h.RunUntil(Sec(390));
        Check(h.Commands.Count == 3 && h.View(s).LowDisabled, "The third failure disables Low for this generation.");
        h.RunUntil(Sec(1200));
        Check(h.Commands.Count == 3 && h.View(s).Reason == PolicyReason.SessionFailureLimit, "No further attempts for this generation (bounded retry).");
        s.Id = h.NewGuid(); s.Env = h.NewGuid(); h.NewBrowser(s);
        h.Lifecycle();
        Check(!h.View(s).LowDisabled && h.View(s).Failures == 0, "A new session generation starts without the old failures.");

        var l = new Harness(PolicyMode.Conservative, PolicyExecution.Adapter);
        Session[] sessions = Enumerable.Range(1, 4).Select(index => l.Add($"acct-{index}")).ToArray();
        l.Lifecycle();
        l.Sample();
        l.RunUntil(Sec(30));
        Check(l.Effective(sessions[0]) == MemoryTarget.Low, "Lockout fixture: the first session was applied (fake adapter).");
        l.Adapter = command => new PolicyAck(command.CommandId, command.Target == MemoryTarget.Low ? PolicyOutcome.Failed : PolicyOutcome.Applied, "COMException");
        l.RunUntil(Sec(50));
        Check(l.Engine.IsLockedOut && l.Engine.View().Counters.Failed == 3, "Three failures across sessions within 10 minutes engage the automatic lockout.");
        Check(l.Effective(sessions[0]) == MemoryTarget.Normal && l.Commands.Last().Reason == PolicyReason.FailureLockout && l.Commands.Last().Safety,
            "The lockout restores Normal on the session that was at Low, immediately.");
        int count = l.Commands.Count;
        l.RunUntil(Sec(1200));
        Check(l.Commands.Count == count, "While locked out nothing is proposed, for the rest of the run.");
        l.Adapter = null;
        l.Engine.ClearLockout(l.Now);
        l.RunUntil(Sec(1240));
        Check(!l.Engine.IsLockedOut && l.Effective(sessions[0]) == MemoryTarget.Low, "Only an explicit recovery clears the lockout; then the mode resumes.");
    }

    private static void TestFailedRestorationStaysUnresolved()
    {
        var p = ResourcePolicyParameters.Default with { LockoutFailures = 50 };
        var h = new Harness(PolicyMode.Conservative, PolicyExecution.Adapter, p);
        Session s = h.Add("acct-1");
        h.Lifecycle();
        h.Sample();
        h.RunUntil(Sec(30));
        h.Adapter = command => new PolicyAck(command.CommandId, PolicyOutcome.Failed, "COMException");
        s.Presence = SessionPresence.Visible;
        h.Now = Sec(31);
        h.Lifecycle();
        SessionPolicyView view = h.View(s);
        Check(view.RestoreUnresolved && view.Effective is null && view.ConfirmedBy == TargetConfirmation.Unresolved,
            "A failed Normal restoration is reported as unresolved (target unknown), never as Normal.");
        h.RunUntil(Sec(35.9), interval: 0.1);
        Check(h.Commands.Count == 2, "No retry before the 5 s retry delay.");
        h.RunUntil(Sec(36.1), interval: 0.1);
        Check(h.Commands.Count == 3, "The restoration is retried after 5 s.");
        h.RunUntil(Sec(400));
        Check(h.Commands.Count == 5 && h.View(s).RestoreUnresolved && h.View(s).Reason == PolicyReason.RestoreUnresolved,
            "After the bounded retries (5 s, 30 s, 120 s) it stays explicitly unresolved, with no endless retry loop.");
        h.Adapter = null;
        s.Presence = SessionPresence.Background;
        h.Lifecycle();
        s.Presence = SessionPresence.Visible;
        h.Lifecycle();
        Check(h.Effective(s) == MemoryTarget.Normal && !h.View(s).RestoreUnresolved, "A new trigger (presence change) retries, and a confirmed restoration resolves it.");
    }

    private static void TestUnsupportedSuspendedTimeoutStale()
    {
        var u = new Harness(PolicyMode.Conservative, PolicyExecution.Adapter);
        Session a = u.Add("acct-a"), b = u.Add("acct-b");
        u.Lifecycle();
        u.Sample();
        u.Adapter = command => new PolicyAck(command.CommandId, PolicyOutcome.Unsupported);
        u.RunUntil(Sec(600));
        Check(u.Commands.Count == 1 && u.Engine.View().ApiUnsupported && u.View(b).Reason == PolicyReason.ApiUnsupported,
            "Unsupported memory-target API: one attempt, then optimization is unavailable for the run (no repeated writes).");

        var s = new Harness(PolicyMode.Conservative, PolicyExecution.Adapter);
        Session v = s.Add("acct-1");
        s.Lifecycle();
        s.Sample();
        s.Adapter = command => new PolicyAck(command.CommandId, PolicyOutcome.Suspended);
        s.RunUntil(Sec(600));
        Check(s.Commands.Count == 1 && s.View(v).Reason == PolicyReason.Suspended, "A view suspended by something else is left alone after one refused attempt.");

        var t = new Harness(PolicyMode.Conservative, PolicyExecution.Adapter, ResourcePolicyParameters.Default with { LockoutFailures = 50 });
        Session w = t.Add("acct-1");
        t.Lifecycle();
        t.Sample();
        t.Adapter = _ => null;
        t.RunUntil(Sec(59));
        Check(t.View(w).Pending is not null, "An unacknowledged Low stays pending before the timeout.");
        t.RunUntil(Sec(60));
        PolicyCommand assert = t.Commands.Last();
        Check(t.Engine.View().Counters.Timeouts == 1 && t.View(w).Failures == 1 && t.View(w).Confirmed is null &&
              t.View(w).ConfirmedBy == TargetConfirmation.Unresolved && t.Commands.Count == 2 && assert.Target == MemoryTarget.Normal &&
              assert.IssuedAt == Sec(60) && t.View(w).Pending == assert,
            "No acknowledgement within 30 s is a failure (AcknowledgementTimeout), never a success: the level is unknown (not assumed Normal) and Normal is asserted at once.");
        t.Adapter = command => new PolicyAck(command.CommandId, PolicyOutcome.Applied);
        t.Acknowledge(assert, PolicyOutcome.Applied);
        Check(t.View(w).Confirmed == MemoryTarget.Normal && !t.View(w).RestoreUnresolved && t.View(w).ConfirmedBy == TargetConfirmation.Applied,
            "Only a confirmed Normal resolves the unknown level after a timeout.");

        var st = new Harness(PolicyMode.Conservative, PolicyExecution.Adapter);
        Session x = st.Add("acct-1");
        st.Lifecycle();
        st.Sample();
        st.Adapter = command => new PolicyAck(command.CommandId, PolicyOutcome.Stale);
        st.RunUntil(Sec(29));
        st.Now = Sec(30);
        Check(Lows(st.Step()) == 1 && st.View(x).Effective == MemoryTarget.Normal && st.Engine.View().Counters.Stale == 1,
            "A Low refused as stale changes nothing: the session stays at Normal.");
        st.Adapter = null;
        st.Now = Sec(31);
        Check(st.Step().IsEmpty && st.View(x).Reason == PolicyReason.IdentityUnverified,
            "A stale Low (live browser differs) requires a new verification before any further Low.");
        st.Sample();
        st.RunUntil(Sec(100));
        Check(st.Effective(x) == MemoryTarget.Low, "After re-verification by a current snapshot, Low proceeds.");
    }

    private static void TestExecutionSeparation()
    {
        var (h, s) = Single(PolicyMode.Conservative);
        h.Adapter = command => new PolicyAck(command.CommandId, PolicyOutcome.Applied);
        PolicyEvaluation evaluation = default!;
        h.RunUntil(Sec(25));
        h.Now = Sec(30);
        evaluation = h.Engine.Evaluate(new PolicyInput(h.Now, PolicyEventKind.Tick, h.Mode, false, false, h.Facts()));
        h.Engine.Acknowledge(new PolicyAck(evaluation.Commands.Single().CommandId, PolicyOutcome.Applied), h.Now);
        PolicyEngineView view = h.Engine.View();
        Check(view.Counters.InvariantViolations == 1 && view.LockedOut,
            "Shadow mode refuses an 'Applied' result: it is an invariant violation and engages the lockout.");
        var a = new PolicyEngine(PolicyExecution.Adapter);
        Check(a.Execution == PolicyExecution.Adapter && new ShadowPolicySink().Execution == PolicyExecution.Shadow,
            "Execution is explicit: the shadow sink is Shadow; only a future adapter could be Adapter.");
    }

    // ------------------------------------------------------------------ deduplication, stagger, history, sizes

    private static void TestDeduplicationAndStagger()
    {
        var h = new Harness(PolicyMode.Conservative);
        Session[] sessions = Enumerable.Range(1, 4).Select(index => h.Add($"acct-{index}")).ToArray();
        h.Lifecycle();
        h.Sample();
        h.RunUntil(Sec(30));
        Check(h.Commands.Count == 1, "Four sessions due at once: one Low per evaluation (global stagger).");
        h.RunUntil(Sec(45));
        Check(h.Commands.Count == 4 && h.Commands.Zip(h.Commands.Skip(1)).All(pair => pair.Second.IssuedAt - pair.First.IssuedAt >= Sec(5)),
            "The other three follow at least 5 s apart.");
        for (int index = 0; index < 50; index++) h.Step(PolicyEventKind.Tick);
        h.RunUntil(Sec(900));
        Check(h.Commands.Count == 4, "Repeated identical inputs (50 ticks at one instant, then 14 minutes) never duplicate an action.");
    }

    private static void TestBoundedHistory()
    {
        var p = ResourcePolicyParameters.Default with { HistoryCapacity = 64 };
        var h = new Harness(PolicyMode.Conservative, parameters: p);
        h.Add("acct-1");
        h.Lifecycle();
        h.Sample();
        h.RunUntil(Sec(120));
        int steady = h.Engine.History.Count;
        h.RunUntil(Sec(3600));
        Check(h.Engine.History.Count == steady, "An unchanged decision is not logged again every 5 s (one hour of steady state adds nothing).");
        Session s = h.Sessions[0];
        for (int index = 0; index < 2000; index++)
        {
            s.Presence = index % 2 == 0 ? SessionPresence.Visible : SessionPresence.Background;
            h.Now += Sec(1);
            h.Lifecycle();
        }
        Check(h.Engine.History.Count == 64 && h.Engine.View().Counters.HistoryDropped > 0 &&
              h.Engine.History.Zip(h.Engine.History.Skip(1)).All(pair => pair.Second.Sequence == pair.First.Sequence + 1),
            "History is a bounded ring: 64 entries kept in order, older ones dropped and counted.");
        Check(typeof(PolicyDecisionRecord).GetProperties().All(property => property.Name is not ("ProfileId" or "Account" or "Url" or "Path")) &&
              h.Engine.History.All(record => record.FailureType is null || record.FailureType.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_')),
            "History records hold ordinals and codes only: no profile ID, account, URL or path, and failure types are sanitized names.");
        var e = new PolicyEngine(PolicyExecution.Adapter);
        e.Evaluate(new PolicyInput(TimeSpan.Zero, PolicyEventKind.Lifecycle, PolicyMode.Conservative, false, false,
            [new PolicySessionFact("p", Guid.NewGuid(), Guid.NewGuid(), SessionState.Running, SessionPresence.Background, false)]));
        Check(e.History.All(record => record.FailureType is null), "Lifecycle records carry no free text.");
    }

    private static void TestZeroAndFleetSizes()
    {
        var zero = new Harness(PolicyMode.Conservative);
        zero.Lifecycle();
        zero.RunUntil(Sec(600));
        Check(zero.Commands.Count == 0 && zero.Engine.TrackedSessions == 0, "Zero sessions: ten minutes of samples and ticks produce nothing.");
        foreach (int count in new[] { 1, 4, 8, 12, 16 })
        {
            var h = new Harness(PolicyMode.Conservative);
            int visible = Math.Min(4, Math.Max(1, count / 4));
            Session[] sessions = Enumerable.Range(1, count)
                .Select(index => h.Add($"acct-{index:00}", index <= visible ? SessionPresence.Visible : SessionPresence.Background)).ToArray();
            h.Lifecycle();
            h.Sample();
            h.RunUntil(Sec(30 + 5 * count + 10));
            int background = count - visible;
            Check(sessions.Skip(visible).All(session => h.Effective(session) == MemoryTarget.Low) &&
                  sessions.Take(visible).All(session => h.Effective(session) == MemoryTarget.Normal) && Lows(h.Commands) == background,
                $"{count}-session fixture: {background} background sessions reach Low (staggered), {visible} visible stay Normal.");
            foreach (Session session in sessions) session.Presence = SessionPresence.Visible;
            h.Now += Sec(1);
            Check(Normals(h.Lifecycle()) == background, $"{count}-session fixture: showing all restores the {background} at once.");
        }
    }

    private static void TestValidator()
    {
        var (h, s) = Single(PolicyMode.Conservative);
        h.RunUntil(Sec(10));
        PolicyCommand Low(Session session) => new(1, h.Engine.ModeEpoch, 1, session.Profile, session.Id, session.Env, session.Browser!.Value,
            MemoryTarget.Low, PolicyReason.BackgroundDwellElapsed, false, h.Now);
        Check(h.Engine.Validate(Low(s), h.Now) == "dwell", "Validator: a Low before the dwell is refused ('dwell').");
        h.RunUntil(Sec(29));
        Check(h.Engine.Validate(Low(s) with { ModeEpoch = h.Engine.ModeEpoch - 1 }, Sec(35)) == "epoch", "Validator: a Low from an old mode epoch is refused.");
        Check(h.Engine.Validate(Low(s) with { Browser = new BrowserIdentity(1, 1) }, h.Now) == "identity", "Validator: a Low for another browser instance is refused.");
        Check(h.Engine.Validate(Low(s) with { SessionId = Guid.NewGuid() }, h.Now) == "identity", "Validator: a Low for another generation is refused.");
        Check(h.Engine.Validate(Low(s) with { ProfileId = "nobody" }, h.Now) == "unknown-session", "Validator: a Low for an unknown session is refused.");
        Check(h.Engine.Validate(Low(s) with { Target = MemoryTarget.Normal }, h.Now) is null, "Validator: Normal for the current identity is always allowed.");
        s.Presence = SessionPresence.Visible;
        h.Lifecycle();
        Check(h.Engine.Validate(Low(s), Sec(60)) == "visible", "Validator: a Low for a visible session is refused.");
        var (b, bs) = Single(PolicyMode.Balanced);
        b.RunUntil(Sec(200));
        Check(b.Engine.Validate(Low(bs) with { ModeEpoch = b.Engine.ModeEpoch, Browser = bs.Browser!.Value }, b.Now) == "pressure",
            "Validator: a Balanced Low without a sustained, known episode is refused.");
        var (p, ps) = Single(PolicyMode.Performance);
        p.RunUntil(Sec(200));
        Check(p.Engine.Validate(Low(ps) with { ModeEpoch = p.Engine.ModeEpoch, Browser = ps.Browser!.Value }, p.Now) == "mode",
            "Validator: any Low in Performance is refused.");
        var (i, isess) = Single(PolicyMode.Conservative);
        i.RunUntil(Sec(60), samples: false);
        Check(i.Engine.Validate(Low(isess) with { ModeEpoch = i.Engine.ModeEpoch, Browser = isess.Browser!.Value }, i.Now) == "identity-unverified",
            "Validator: a Low without a current identity confirmation is refused.");
    }

    // ------------------------------------------------------------------ randomized state-machine sequences

    private static void TestRandomizedSequences()
    {
        const int seeds = 300, steps = 500;
        long transitions = 0, lows = 0, normals = 0;
        for (int seed = 1; seed <= seeds; seed++)
        {
            (int t, int l, int n, string trace) first = RandomRun(seed, steps, PolicyExecution.Shadow);
            (int t, int l, int n, string trace) second = RandomRun(seed, steps, PolicyExecution.Shadow);
            Require(first.trace == second.trace, $"seed {seed} is deterministic");
            transitions += first.t; lows += first.l; normals += first.n;
            RandomRun(seed, steps / 2, PolicyExecution.Adapter);
        }
        Check(transitions > 0 && lows > 100 && normals > 100,
            $"Randomized: {seeds} seeds × {steps} steps ({transitions:N0} transitions, {lows:N0} Lows, {normals:N0} Normals), every invariant held after every transition.");
        Check(true, "Randomized: each seed replayed twice gives the identical command and history trace (determinism).");
    }

    private static (int Transitions, int Lows, int Normals, string Trace) RandomRun(int seed, int steps, PolicyExecution execution)
    {
        var random = new Random(seed);
        var parameters = ResourcePolicyParameters.Default with { HistoryCapacity = 64 };
        var h = new Harness((PolicyMode)random.Next(3), execution, parameters, new Random(seed * 7919));
        var acks = new Queue<PolicyCommand>();
        if (execution == PolicyExecution.Adapter)
            h.Adapter = command => random.Next(10) switch
            {
                0 => new PolicyAck(command.CommandId, PolicyOutcome.Failed, "COMException"),
                1 => new PolicyAck(command.CommandId, PolicyOutcome.Stale),
                2 => null,
                _ => new PolicyAck(command.CommandId, PolicyOutcome.Applied)
            };
        int transitions = 0;
        for (int index = 0; index < 1 + random.Next(6); index++) h.Add($"acct-{index}", random.Next(2) == 0 ? SessionPresence.Visible : SessionPresence.Background);
        h.Lifecycle();
        for (int step = 0; step < steps; step++)
        {
            transitions++;
            switch (random.Next(20))
            {
                case 0 or 1 or 2 or 3:
                    h.Now += Sec(random.Next(1, 40));
                    h.Step();
                    break;
                case 4 or 5 or 6:
                    h.Pressure = (PhysicalPressureLevel)random.Next(4);
                    h.Commit = random.Next(4) == 0;
                    foreach (Session session in h.Sessions) session.Reported = random.Next(8) != 0;
                    h.Now += Sec(random.Next(0, 8));
                    if (random.Next(10) == 0) h.Step(PolicyEventKind.Sample, h.MakeSample(h.Wall - TimeSpan.FromSeconds(random.Next(0, 10))));
                    else h.Sample();
                    break;
                case 7 or 8:
                    if (h.Sessions.Count > 0) { Session s = h.Sessions[random.Next(h.Sessions.Count)]; s.Presence = s.Presence == SessionPresence.Visible ? SessionPresence.Background : SessionPresence.Visible; h.Lifecycle(); }
                    break;
                case 9:
                    if (h.Sessions.Count > 0) { h.Sessions[random.Next(h.Sessions.Count)].PoppedOut ^= true; h.Lifecycle(); }
                    break;
                case 10:
                    if (h.Sessions.Count > 0)
                    {
                        Session s = h.Sessions[random.Next(h.Sessions.Count)];
                        s.State = s.State switch
                        {
                            SessionState.Running => random.Next(2) == 0 ? SessionState.Faulted : SessionState.Stopping,
                            SessionState.Faulted => SessionState.Running,
                            _ => s.State
                        };
                        if (s.State == SessionState.Running) h.NewBrowser(s);
                        h.Lifecycle();
                    }
                    break;
                case 11:
                    if (h.Sessions.Count > 0) { h.Sessions.RemoveAt(random.Next(h.Sessions.Count)); h.Lifecycle(); }
                    break;
                case 12:
                    if (h.Sessions.Count < 16) { h.Add($"acct-n{step}", random.Next(2) == 0 ? SessionPresence.Visible : SessionPresence.Background, random.Next(3) == 0 ? SessionState.Starting : SessionState.Running); h.Lifecycle(); }
                    break;
                case 13:
                    if (h.Sessions.Count > 0) { Session s = h.Sessions[random.Next(h.Sessions.Count)]; s.Id = h.NewGuid(); s.Env = h.NewGuid(); h.NewBrowser(s); s.State = SessionState.Running; h.Lifecycle(); }
                    break;
                case 14:
                    h.Mode = (PolicyMode)random.Next(3);
                    h.Step(PolicyEventKind.Configuration);
                    break;
                case 15:
                    h.Disabled = random.Next(3) == 0;
                    h.Minimized = random.Next(2) == 0;
                    h.Step(PolicyEventKind.Configuration);
                    break;
                case 16:
                    if (h.Sessions.Count > 0) { Session s = h.Sessions[random.Next(h.Sessions.Count)]; if (s.State == SessionState.Starting) { s.State = SessionState.Running; h.Lifecycle(); } else if (random.Next(4) == 0) { h.NewBrowser(s); h.Sample(); } }
                    break;
                case 17:
                    if (h.Unacknowledged.Count > 0)
                    {
                        PolicyCommand command = h.Unacknowledged[random.Next(h.Unacknowledged.Count)];
                        h.Acknowledge(command, (PolicyOutcome)(1 + random.Next(5)), "COMException");
                    }
                    break;
                case 18:
                    if (random.Next(5) == 0) h.Engine.ClearLockout(h.Now);
                    h.Now += Sec(random.Next(0, 3));
                    h.Step();
                    break;
                default:
                    h.Now = h.Now - Sec(random.Next(0, 3));   // occasional clock regression (tolerated, counted)
                    h.Step();
                    h.Now = h.Engine.View().Now;
                    break;
            }
        }
        h.Step(PolicyEventKind.Shutdown);
        string trace = string.Join(";", h.Commands.Select(c => $"{c.CommandId}:{c.SessionOrdinal}:{c.Target}:{c.Reason}:{c.IssuedAt.Ticks}")) + "|" +
                       string.Join(";", h.Engine.History.Select(r => $"{r.Sequence}:{r.SessionOrdinal}:{r.Reason}:{r.At.Ticks}"));
        return (transitions, Lows(h.Commands), Normals(h.Commands), trace);
    }

    // ------------------------------------------------------------------ observations and service

    private static void TestObservationsFromSnapshots()
    {
        const long MiB = 1L << 20;
        var lab = new Lab(census: true, system: true);
        lab.System = new SystemMemoryInfo(16L << 30, 2L << 30, 20L << 30, 40L << 30, 88, false);
        lab.P(1, null, MonitoredProcessKind.Host, 100 * MiB);
        Guid env = lab.Account("acct-a", "game-1", presence: SessionPresence.Background);
        lab.P(2, env, MonitoredProcessKind.Browser, 50 * MiB, created: lab.FileTime - 600 * TimeSpan.TicksPerSecond);
        lab.P(3, env, MonitoredProcessKind.Renderer, 80 * MiB);
        Guid ambiguous = lab.Account("acct-b", "game-1");
        lab.P(4, ambiguous, MonitoredProcessKind.Browser, 50 * MiB);
        lab.P(5, ambiguous, MonitoredProcessKind.Browser, 50 * MiB);
        Guid replaced = lab.Account("acct-c", "game-1");
        lab.P(6, replaced, MonitoredProcessKind.Browser, 50 * MiB, created: lab.FileTime, observedBefore: lab.FileTime - 1);
        Guid shared = lab.Env(leases: 2);
        lab.Owner("acct-d", "game-1", shared);
        lab.Owner("acct-e", "game-1", shared);
        lab.P(7, shared, MonitoredProcessKind.Browser, 50 * MiB);
        ResourceSnapshot snapshot = lab.Sampler.Sample();
        PolicySample sample = PolicyObservations.FromSnapshot(snapshot, ResourcePolicyParameters.Default);
        ResourceSessionOwner a = lab.Sessions.Single(owner => owner.ProfileId == "acct-a");
        Check(sample.Physical == PhysicalPressureLevel.Elevated && sample.MeasuredAt == snapshot.Attribution!.MeasuredAt,
            "Snapshot → policy facts: the physical level and measurement time come from the existing monitor's snapshot.");
        Check(sample.Sessions["acct-a"] is { Browser: BrowserIdentity browser } observed && observed.SessionId == a.SessionId &&
              observed.EnvironmentId == env && browser.ProcessId == 2 && browser.CreationFileTime == lab.FileTime - 600 * TimeSpan.TicksPerSecond,
            "The browser identity is the account's own browser process with its creation time.");
        Check(sample.Sessions["acct-b"].Browser is null && sample.Sessions["acct-c"].Browser is null &&
              sample.Sessions["acct-d"].Browser is null && sample.Sessions["acct-e"].Browser is null,
            "No identity when ambiguous (two browser processes), when the PID was replaced, or for a shared environment.");
        Check(snapshot.Attribution!.CensusFreshness != CensusFreshness.NotConfigured &&
              typeof(PolicySample).GetProperties().All(property => !property.PropertyType.Name.Contains("Census")),
            "The complementary process census is not part of the policy facts (it never gates or targets a decision).");
    }

    internal sealed class FakeFeed : IResourceSnapshotFeed
    {
        private EventHandler<ResourceSnapshot>? _sampled;
        private EventHandler? _ticked;
        public ResourceSnapshot? Latest { get; private set; }
        public IReadOnlyList<ResourceSnapshot> History => Latest is null ? [] : [Latest];
        public IReadOnlyList<ResourceMonitorFault> Faults => [];
        public event EventHandler<ResourceSnapshot>? Sampled { add => _sampled += value; remove => _sampled -= value; }
        public event EventHandler? Ticked { add => _ticked += value; remove => _ticked -= value; }
        public (int Sampled, int Ticked) Handlers => (_sampled?.GetInvocationList().Length ?? 0, _ticked?.GetInvocationList().Length ?? 0);
        public void Publish(ResourceSnapshot snapshot) { Latest = snapshot; _sampled?.Invoke(this, snapshot); }
        public void Tick() => _ticked?.Invoke(this, EventArgs.Empty);
    }

    internal sealed class FakeSessions : IPolicySessionSource
    {
        public readonly List<PolicySessionFact> Facts = [];
        public bool Throws;
        private EventHandler? _changed;
        public bool ApplicationMinimized { get; set; }
        public event EventHandler? Changed { add => _changed += value; remove => _changed -= value; }
        public int Handlers => _changed?.GetInvocationList().Length ?? 0;
        public IReadOnlyList<PolicySessionFact> Current() => Throws ? throw new InvalidOperationException("facts") : Facts.ToArray();
        public void Raise() => _changed?.Invoke(this, EventArgs.Empty);
    }

    internal sealed class FakeClock : IPolicyClock
    {
        public TimeSpan Now { get; set; }
    }

    /// <summary>A Lab fleet with one background account and its browser, plus the matching authoritative facts.</summary>
    internal static (Lab Lab, FakeFeed Feed, FakeSessions Sessions, FakeClock Clock, ResourcePolicyService Service) ServiceFixture()
    {
        const long MiB = 1L << 20;
        var lab = new Lab(system: true);
        lab.System = new SystemMemoryInfo(16L << 30, 8L << 30, 20L << 30, 40L << 30, 50, false);
        lab.P(1, null, MonitoredProcessKind.Host, 100 * MiB);
        Guid env = lab.Account("acct-a", "game-1", presence: SessionPresence.Background);
        lab.P(2, env, MonitoredProcessKind.Browser, 50 * MiB);
        lab.P(3, env, MonitoredProcessKind.Renderer, 80 * MiB);
        ResourceSessionOwner owner = lab.Sessions[0];
        var sessions = new FakeSessions();
        sessions.Facts.Add(new PolicySessionFact(owner.ProfileId, owner.SessionId, env, SessionState.Running, SessionPresence.Background, false));
        var feed = new FakeFeed();
        var clock = new FakeClock();
        var service = new ResourcePolicyService(feed, sessions, clock);
        return (lab, feed, sessions, clock, service);
    }

    private static void TestService()
    {
        var (lab, feed, sessions, clock, service) = ServiceFixture();
        Check(feed.Handlers == (0, 0) && sessions.Handlers == 0 && !service.IsAttached, "Service: nothing is subscribed before Start.");
        service.Start();
        service.Start();
        Check(feed.Handlers == (1, 1) && sessions.Handlers == 1 && service.IsAttached,
            "Service: Start subscribes once (idempotent) to the existing feed's Sampled and Ticked and to session changes; no sampler or timer of its own.");
        Check(service.ConfiguredMode == PolicyMode.Performance && service.Lanes.Select(lane => lane.Mode).SequenceEqual(ResourcePolicyService.SimulatedModes) &&
              service.Lanes.All(lane => lane.Engine.Execution == PolicyExecution.Shadow && lane.Sink is ShadowPolicySink),
            "Service: the configured mode is Performance (O5); Balanced and Conservative are simulated lanes, every lane shadow-only.");
        for (int second = 0; second <= 60; second += 5)
        {
            clock.Now = Sec(second);
            lab.At = ResourceHardeningTests.Epoch + TimeSpan.FromSeconds(second);
            feed.Tick();
            feed.Publish(lab.Sampler.Sample());
        }
        PolicyEngineView conservative = service.Lanes[2].Engine.View(), performance = service.Lanes[0].Engine.View(), balanced = service.Lanes[1].Engine.View();
        Check(conservative.EffectiveLow == 1 && conservative.Sessions[0].ConfirmedBy == TargetConfirmation.Simulated &&
              service.Lanes[2].Sink.LowRecorded == 1,
            "Service: from the real snapshot path, Conservative's lane records one simulated Low after the dwell.");
        Check(performance.EffectiveLow == 0 && performance.Counters.LowCommands == 0 && balanced.Counters.LowCommands == 0,
            "Service: the configured Performance lane and Balanced (no pressure) propose no Low.");
        sessions.Facts[0] = sessions.Facts[0] with { Presence = SessionPresence.Visible };
        clock.Now = Sec(61);
        sessions.Raise();
        Check(service.Lanes[2].Engine.View().EffectiveLow == 0 && service.Lanes[2].Sink.NormalRecorded == 1,
            "Service: a presence change is evaluated immediately from the session event (restore without waiting for a snapshot).");
        int changed = 0;
        service.Changed += (_, _) => changed++;
        service.Changed += (_, _) => throw new InvalidOperationException("subscriber");
        sessions.Throws = true;
        sessions.Raise();
        sessions.Throws = false;
        feed.Tick();
        Check(service.Faults >= 2 && service.LastFaultType is "InvalidOperationException" && changed == 2,
            "Service: a throwing session source or Changed subscriber is contained and counted, never propagated into the session lifecycle.");
        Check(service.Evaluations > 20 && service.MaxEvaluationCost > TimeSpan.Zero, "Service: evaluation cost and allocations are measured.");
        service.Dispose();
        service.Dispose();
        Check(feed.Handlers == (0, 0) && sessions.Handlers == 0 && service.ChangedSubscribers == 0 &&
              service.Lanes.All(lane => lane.Engine.IsShutDown),
            "Service: Dispose (idempotent) removes every subscription and shuts every engine down.");
        long evaluations = service.Evaluations;
        feed.Tick();
        sessions.Raise();
        Check(service.Evaluations == evaluations, "Service: after Dispose, feed and session events are not evaluated.");
        bool refused;
        try { service.Start(); refused = false; } catch (ObjectDisposedException) { refused = true; }
        Check(refused, "Service: a disposed service cannot be restarted.");
    }

    private static void TestProductionSeparation()
    {
        Assembly product = typeof(PolicyEngine).Assembly;
        Type[] sinks = product.GetTypes().Where(type => typeof(IPolicyCommandSink).IsAssignableFrom(type) && type is { IsInterface: false, IsAbstract: false }).ToArray();
#if DRIFTR_EXPERIMENTAL_CAPACITY
        // Phase 5E.2: the experimental build adds exactly one more sink, the isolated memory-target adapter.
        Check(sinks.Length == 2 && sinks.Contains(typeof(ShadowPolicySink)) && sinks.Any(type => type.Name == "MemoryTargetAdapter"),
            "Experimental build: two command sinks, ShadowPolicySink and the isolated memory-target adapter (Phase 5E.2).");
#else
        Check(sinks.Length == 1 && sinks[0] == typeof(ShadowPolicySink),
            "The product contains exactly one command sink, ShadowPolicySink: no memory-target adapter exists in a production build.");
#endif
        Check(typeof(ShadowPolicySink).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).All(field => field.FieldType == typeof(long)),
            "The shadow sink holds counters only: no browser, host, environment or process reference.");
        Type[] policyTypes = product.GetTypes().Where(type => type.Namespace == "PokeQuad.Resources.Policy").ToArray();
        string[] forbiddenNamespaces = ["Microsoft.Web.WebView2", "System.Windows"];
        bool touches(Type type) => type.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Any(field => forbiddenNamespaces.Any(ns => field.FieldType.Namespace?.StartsWith(ns, StringComparison.Ordinal) == true));
        Check(policyTypes.Length > 5 && !policyTypes.Any(touches), "No policy type holds a WebView2 or WPF reference.");
        Check(typeof(ResourcePolicyService).GetConstructors().SelectMany(ctor => ctor.GetParameters())
                  .All(parameter => parameter.ParameterType != typeof(LibraryPreferences) && parameter.ParameterType.Namespace?.EndsWith(".Library", StringComparison.Ordinal) != true),
            "O5: the service never receives the saved library preferences, so a saved 'Balanced' cannot activate optimization.");
        Check(LibraryPreferences.Default.PerformanceMode == PerformanceMode.Balanced,
            "Recorded risk: the saved preference still defaults to Balanced (unchanged); the shadow service ignores it and the configured mode stays Performance.");
#if DRIFTR_EXPERIMENTAL_CAPACITY
        Check(typeof(ResourcePolicyService).GetMethod("SimulateMode", BindingFlags.Instance | BindingFlags.NonPublic) is not null,
            "Experimental build: the isolated fixture can drive simulated mode changes.");
#else
        Check(typeof(ResourcePolicyService).GetMethod("SimulateMode", BindingFlags.Instance | BindingFlags.NonPublic) is null &&
              typeof(ResourcePolicyService).GetProperty("InjectedPressure", BindingFlags.Instance | BindingFlags.NonPublic) is null &&
              typeof(ShadowPolicyLane).GetMethod("SimulateMode", BindingFlags.Instance | BindingFlags.NonPublic) is null,
            "Production build: no mode selector, disable switch or pressure injection exists (experimental fixture only).");
#endif
        string root = SourceRoot();
        var writes = new System.Text.RegularExpressions.Regex(@"MemoryUsageTargetLevel\s*=(?!=)|TrySuspendAsync|EmptyWorkingSet|SetProcessWorkingSetSize|ClearBrowsingDataAsync\(\s*\)");
        Check(writes.IsMatch("core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;") && writes.IsMatch("await core.TrySuspendAsync();") &&
              !writes.IsMatch("core.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Normal"),
            "Source scan control: the pattern finds a memory-target write and a suspension, and ignores a read-only comparison.");
        string[] scanned = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "Tests" or "Diagnostics")).ToArray();
        // Phase 5E.2: exactly one file may write a memory target, and only inside the experimental build: the whole file is
        // under #if DRIFTR_EXPERIMENTAL_CAPACITY, and it contains no suspension, trimming or clearing.
        string allowed = Path.Combine("Controls", "BrowserPanel.ExperimentalMemory.cs");
        string[] offenders = scanned.Where(path => writes.IsMatch(File.ReadAllText(path))).Select(path => Path.GetRelativePath(root, path))
            .Where(path => path != allowed).ToArray();
        Check(scanned.Length > 50 && scanned.Any(path => path.EndsWith("PolicyEngine.cs", StringComparison.Ordinal)) && offenders.Length == 0,
            $"Product source ({scanned.Length} files, policy included) never sets a memory target, suspends, trims or clears a browser outside the experimental writer" +
            (offenders.Length == 0 ? "." : $": {string.Join(", ", offenders)}."));
        // Public source trees omit the experimental writer; the offender scan above still covers every product file.
        string[] writer = File.Exists(Path.Combine(root, allowed)) ? File.ReadAllLines(Path.Combine(root, allowed)) : [];
        var suspendOrTrim = new System.Text.RegularExpressions.Regex(@"TrySuspendAsync|\.Resume\(|EmptyWorkingSet|SetProcessWorkingSetSize|ClearBrowsingData|\.Reload\(|Navigate\(|\.Kill\(");
        if (writer.Length > 0)
            Check(writer[0] == "#if DRIFTR_EXPERIMENTAL_CAPACITY || DRIFTR_OWNER_PREVIEW" && writer[^1] == "#endif" &&
                  writer.Count(line => line.TrimStart().StartsWith("#endif", StringComparison.Ordinal)) == 1 &&
                  !writer.Any(line => line.TrimStart().StartsWith("#else", StringComparison.Ordinal) || line.TrimStart().StartsWith("#elif", StringComparison.Ordinal)) &&
                  System.Text.RegularExpressions.Regex.Matches(string.Join("\n", writer), @"MemoryUsageTargetLevel\s*=(?!=)").Count == 1 &&
                  !suspendOrTrim.IsMatch(string.Join("\n", writer.Where(line => !line.TrimStart().StartsWith("///", StringComparison.Ordinal)))),
                "The only memory-target writer is wholly experimental (#if DRIFTR_EXPERIMENTAL_CAPACITY), has one assignment and never suspends, reloads, navigates, trims or clears.");
        string engine = string.Concat(Directory.EnumerateFiles(Path.Combine(root, "Resources", "Policy"), "*.cs")
            .Where(path => !path.EndsWith("ResourcePolicyService.cs", StringComparison.Ordinal)).Select(File.ReadAllText));
        Check(new[] { "DateTime.Now", "DateTimeOffset.UtcNow", "DateTime.UtcNow", "Stopwatch", "Timer", "Thread", "Task.", "File.", "HttpClient", "Dispatcher" }
                  .All(token => !engine.Contains(token, StringComparison.Ordinal)),
            "The engine files read no clock, timer, thread, task, file, network or dispatcher (time is an input).");
    }

    internal static string SourceRoot()
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "PokeQuad.csproj"))) directory = Path.GetDirectoryName(directory);
        return directory ?? throw new InvalidOperationException("Source root not found.");
    }

    private sealed class Names : IResourceDirectory
    {
        public string? AccountName(string profileId) => profileId == "acct-a" ? "Cinder" : null;
        public ResourceGameIdentity? Game(string gameId) => null;
        public int SessionLimit => 4;
        public int SavedAccounts => 1;
    }

    private static void TestShadowModel()
    {
        var unavailable = new ShadowPolicyModel(null, new Names());
        Check(!unavailable.IsAvailable && unavailable.UnavailableText.Length > 0 && unavailable.Lanes.Count == 3 && unavailable.Sessions.Count == 0,
            "Shadow model: without a service it says the simulation is not running.");
        var (lab, feed, sessions, clock, service) = ServiceFixture();
        service.Start();
        var model = new ShadowPolicyModel(service, new Names());
        model.Attach();
        model.Attach();
        Check(service.ChangedSubscribers == 1, "Shadow model: attaching subscribes once to the service (idempotent).");
        for (int second = 0; second <= 60; second += 5)
        {
            clock.Now = Sec(second);
            lab.At = ResourceHardeningTests.Epoch + TimeSpan.FromSeconds(second);
            feed.Tick();
            feed.Publish(lab.Sampler.Sample());
        }
        ShadowSessionItem row = model.Sessions.Single();
        Check(model.Lanes[0].IsConfigured && model.Lanes[0].BadgeText == "Configured" && model.Lanes[1].BadgeText == "Simulated" &&
              model.Lanes[2].LowText == "1 would be at Low" && model.Lanes[0].LowText == "0 would be at Low",
            "Shadow model: Performance is the configured lane; Conservative would have one session at Low.");
        Check(row.Name == "Cinder" && row.ConservativeLow && row.ConservativeText.StartsWith("Low (simulated)", StringComparison.Ordinal) &&
              row.BalancedText.Contains("No sustained physical memory pressure", StringComparison.Ordinal) && row.PresenceText.StartsWith("Background for", StringComparison.Ordinal),
            "Shadow model: the session row shows its presence, the simulated Low and Balanced's reason.");
        feed.Tick();
        Check(ReferenceEquals(row, model.Sessions.Single()), "Shadow model: session rows are keyed and reused across updates.");
        Check(model.History.Count is > 0 and <= ShadowPolicyModel.HistoryRows && model.History.All(item => !item.SessionText.Contains("acct", StringComparison.Ordinal) &&
              !item.ReasonText.Contains("acct", StringComparison.Ordinal)),
            "Shadow model: history shows at most 12 recent lines, by session ordinal (no account or profile identifier).");
        Check(model.ConfigText.Contains("30 s", StringComparison.Ordinal) && model.ConfigText.Contains("2 min 0 s", StringComparison.Ordinal) &&
              model.PressureText.StartsWith("Physical memory pressure: normal", StringComparison.Ordinal) && model.OverheadText.Contains("nothing written", StringComparison.Ordinal),
            "Shadow model: configuration, pressure and overhead lines are shown.");
        UiText.Instance.Language = UiLanguage.Portuguese;
        Check(model.Lanes[2].LowText == "1 estaria em Low" && model.Lanes[0].BadgeText == "Configurado" && row.ConservativeText.StartsWith("Low (simulado)", StringComparison.Ordinal),
            "Shadow model: PT-BR follows a language change.");
        UiText.Instance.Language = UiLanguage.English;
        Check(Enum.GetValues<PolicyReason>().All(reason => UiText.Keys.Contains($"policy.reason.{reason}")) &&
              Enum.GetValues<PolicyOutcome>().All(outcome => UiText.Keys.Contains($"policy.outcome.{outcome}")) &&
              Enum.GetValues<PhysicalPressureLevel>().All(level => UiText.Keys.Contains($"policy.pressure.{level}")),
            "Every stable reason code, outcome and pressure level has English and Portuguese text.");
        Check(Enum.GetValues<PolicyReason>().Select(reason => (int)reason).Distinct().Count() == Enum.GetValues<PolicyReason>().Length &&
              (int)PolicyReason.BackgroundDwellElapsed == 10 && (int)PolicyReason.SessionVisible == 20 && (int)PolicyReason.InvariantViolation == 83,
            "Reason codes are stable numbers (unique, explicitly assigned).");
        for (int toggle = 0; toggle < 20; toggle++)
        {
            clock.Now = Sec(61 + toggle);
            sessions.Facts[0] = sessions.Facts[0] with { Presence = toggle % 2 == 0 ? SessionPresence.Visible : SessionPresence.Background };
            sessions.Raise();
        }
        int shown = service.Lanes.Sum(lane => lane.Engine.History.Count(record => record.Outcome is null || record.Outcome != PolicyOutcome.Simulated));
        Check(shown > ShadowPolicyModel.HistoryRows && model.History.Count == ShadowPolicyModel.HistoryRows &&
              model.History[0].TimeText == "+00:01:20",
            $"Shadow model: with {shown} displayable records the history shows exactly the newest {ShadowPolicyModel.HistoryRows}.");
        model.Detach();
        model.Detach();
        Check(service.ChangedSubscribers == 0 && !model.IsAttached, "Shadow model: detaching removes its subscription (idempotent).");
        service.Dispose();
    }

    // ------------------------------------------------------------------ overhead

    private static void TestOverhead()
    {
        var h = new Harness(PolicyMode.Conservative);
        for (int index = 1; index <= 16; index++) h.Add($"acct-{index:00}", index <= 4 ? SessionPresence.Visible : SessionPresence.Background);
        h.Lifecycle();
        PolicySample sample = h.MakeSample();
        IReadOnlyList<PolicySessionFact> facts = h.Facts();
        var engine = new PolicyEngine(PolicyExecution.Shadow);
        const int warmup = 2_000, runs = 20_000;
        TimeSpan now = TimeSpan.Zero;
        for (int index = 0; index < warmup; index++)
            engine.Evaluate(new PolicyInput(now += Sec(5), PolicyEventKind.Sample, PolicyMode.Conservative, false, false, facts, sample with { MeasuredAt = Wall0.AddSeconds(index) }));
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        for (int index = 0; index < runs; index++)
            engine.Evaluate(new PolicyInput(now += Sec(5), PolicyEventKind.Sample, PolicyMode.Conservative, false, false, facts, sample with { MeasuredAt = Wall0.AddSeconds(warmup + index) }));
        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        double micro = elapsed.TotalMilliseconds * 1000 / runs;
        double perEvaluation = (double)bytes / runs;
        PolicyOverhead = (micro, perEvaluation);
        Console.WriteLine($"POLICY-OVERHEAD 16 sessions: {micro:0.00} µs and {perEvaluation:0} bytes per steady-state evaluation ({runs:N0} runs).");
        Check(micro < 500 && perEvaluation < 64 * 1024,
            $"Overhead: a steady-state 16-session evaluation takes {micro:0.0} µs and allocates {perEvaluation:0} bytes (bounded, far below the 5 s interval).");
    }

    internal static (double Microseconds, double Bytes) PolicyOverhead;
}
