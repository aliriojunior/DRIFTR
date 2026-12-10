using System.Collections.Immutable;
using System.Diagnostics;
using PokeQuad.Sessions;

namespace PokeQuad.Resources.Policy;

/// <summary>Maps the existing monitor's snapshot to policy facts. Pure; no reads of its own.</summary>
public static class PolicyObservations
{
    /// <summary>
    /// Physical pressure only (O3). Unknown when Windows reported no physical figure, the load is out of range, or no
    /// system reading exists. The low-memory notification is physical evidence on its own. Commit pressure is returned
    /// separately and never raises the physical level.
    /// </summary>
    public static (PhysicalPressureLevel Physical, bool CommitPressure) Classify(SystemMemoryInfo? system, ResourcePolicyParameters parameters)
    {
        if (system is null) return (PhysicalPressureLevel.Unknown, false);
        bool commit = system.CommitAvailable && system.CommitLimitBytes > 0 &&
                      (double)system.CommitChargeBytes / system.CommitLimitBytes >= parameters.CommitPressureFraction;
        bool signal = system.LowMemorySignalAvailable && system.LowMemorySignalled;
        if (signal) return (PhysicalPressureLevel.Elevated, commit);
        if (!system.PhysicalAvailable || system.MemoryLoadPercent is < 0 or > 100) return (PhysicalPressureLevel.Unknown, commit);
        if (system.MemoryLoadPercent >= parameters.PhysicalPressurePercent) return (PhysicalPressureLevel.Elevated, commit);
        return (system.MemoryLoadPercent < parameters.PhysicalRecoveryPercent ? PhysicalPressureLevel.Normal : PhysicalPressureLevel.Band, commit);
    }

    /// <summary>
    /// Browser identity per session generation: the single browser process of the account's own environment, read with
    /// its creation time. Ambiguous (more than one), unread or replaced processes give no identity. The census is not used.
    /// </summary>
    public static PolicySample FromSnapshot(ResourceSnapshot snapshot, ResourcePolicyParameters parameters)
    {
        AttributedResourceSnapshot? attribution = snapshot.Attribution;
        (PhysicalPressureLevel physical, bool commit) = Classify(attribution?.System ?? snapshot.System, parameters);
        var sessions = new Dictionary<string, ObservedSession>(StringComparer.Ordinal);
        if (attribution is not null)
        {
            var browsers = new Dictionary<Guid, BrowserIdentity?>();
            foreach (ResourceProcessRow row in attribution.Processes)
            {
                if (row is not { Kind: MonitoredProcessKind.Browser, Ownership: ResourceOwnership.Account, ReadStatus: ProcessReadStatus.Read,
                        EnvironmentId: Guid environment, CreationFileTime: long created }) continue;
                browsers[environment] = browsers.ContainsKey(environment) ? null : new BrowserIdentity(row.ProcessId, created);
            }
            var duplicates = new HashSet<string>(StringComparer.Ordinal);
            foreach (ResourceAccountRow account in attribution.Accounts)
            {
                ResourceSessionOwner owner = account.Session;
                BrowserIdentity? browser = owner.EnvironmentId is Guid environment ? browsers.GetValueOrDefault(environment) : null;
                if (!sessions.TryAdd(owner.ProfileId, new ObservedSession(owner.SessionId, owner.EnvironmentId, browser)))
                    duplicates.Add(owner.ProfileId);
            }
            foreach (string profile in duplicates) sessions[profile] = sessions[profile] with { Browser = null };
        }
        return new PolicySample(attribution?.MeasuredAt ?? snapshot.At, physical, commit, sessions,
            snapshot.Status == SampleStatus.Failed ? null : MeasuredApplicationRam(attribution, DateTimeOffset.UtcNow, parameters.ObservationMaxAge),
            attribution?.Sessions.Running);
    }

    public static long? MeasuredApplicationRam(AttributedResourceSnapshot? snapshot, DateTimeOffset now, TimeSpan maxAge)
    {
        if (snapshot is not { TopologyComplete: true } || !snapshot.Coverage.IsComplete ||
            now - snapshot.MeasuredAt > maxAge || snapshot.MeasuredAt - now > ResourcePolicyParameters.FutureTolerance)
            return null;
        if (snapshot.Accounts.Any(account => account.Session.State == SessionState.Running &&
            !snapshot.Environments.Any(environment => environment.Environment.EnvironmentId == account.Session.EnvironmentId &&
                environment.Usage.Processes + environment.OverlappingProcesses > 0))) return null;
        ResourceMetric<long> ram = snapshot.Application.PrivateWorkingSet;
        return ram is { Quality: ResourceQuality.Complete, Value: >= 0 } && ram.Measured == ram.Observed &&
            snapshot.Host.PrivateWorkingSet is { Quality: ResourceQuality.Complete, Measured: > 0 } ? ram.Value : null;
    }
}

/// <summary>Monotonic time from the high-resolution performance counter; unaffected by wall-clock changes.</summary>
public sealed class StopwatchPolicyClock : IPolicyClock
{
    private readonly long _start = Stopwatch.GetTimestamp();
    public TimeSpan Now => Stopwatch.GetElapsedTime(_start);
}

/// <summary>
/// The only command sink in the Phase 5E.1 product. It records a command as simulated and returns immediately. It has no
/// browser, host, environment or process reference, so it cannot change any browser.
/// </summary>
public sealed class ShadowPolicySink : IPolicyCommandSink
{
    public PolicyExecution Execution => PolicyExecution.Shadow;
    public long LowRecorded { get; private set; }
    public long NormalRecorded { get; private set; }

    public PolicyAck? Execute(PolicyCommand command)
    {
        if (command.Target == MemoryTarget.Low) LowRecorded++; else NormalRecorded++;
        return new PolicyAck(command.CommandId, PolicyOutcome.Simulated);
    }
}

/// <summary>Authoritative session facts from <see cref="SessionManager"/> and the orchestrator's leases (UI thread).</summary>
public sealed class SessionManagerPolicySource : IPolicySessionSource, IDisposable
{
    private readonly SessionServices _services;
    private readonly Func<string, bool> _isPoppedOut;
    private readonly Func<bool> _isMinimized;
    private bool _disposed;

    public SessionManagerPolicySource(SessionServices services, Func<string, bool> isPoppedOut, Func<bool> isApplicationMinimized)
    {
        _services = services;
        _isPoppedOut = isPoppedOut;
        _isMinimized = isApplicationMinimized;
        _services.Sessions.SessionStateChanged += OnSessionStateChanged;
    }

    public event EventHandler? Changed;
    public bool ApplicationMinimized => _isMinimized();

    public IReadOnlyList<PolicySessionFact> Current()
    {
        IReadOnlyList<SessionHandle> active = _services.Sessions.ActiveSessions;
        var facts = new PolicySessionFact[active.Count];
        for (int index = 0; index < active.Count; index++)
        {
            SessionHandle handle = active[index];
            var lease = _services.Workspace?.Orchestrator.LeaseOf(handle.Profile.Id);
            facts[index] = new PolicySessionFact(handle.Profile.Id, handle.Id, lease is { IsReleased: false } ? lease.Id : null,
                handle.State, handle.Presence, _isPoppedOut(handle.Profile.Id));
        }
        return facts;
    }

    private void OnSessionStateChanged(object? sender, SessionHandle handle)
    {
        if (!_disposed) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Phase 5E.2 (R4): the window calls this whenever its presentation changes without a session event: a pop-out
    /// window opening (before it is shown) or docking back, and every layout placement. Protection therefore never waits
    /// for the monitor's next tick.
    /// </summary>
    public void NotifyPresentationChanged()
    {
        if (!_disposed) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _services.Sessions.SessionStateChanged -= OnSessionStateChanged;
        Changed = null;
    }
}

/// <summary>One simulated mode: its own engine and shadow sink.</summary>
public sealed class ShadowPolicyLane
{
    internal ShadowPolicyLane(PolicyMode mode, ResourcePolicyParameters parameters)
    {
        Mode = mode;
        Engine = new PolicyEngine(PolicyExecution.Shadow, parameters);
    }

    public PolicyMode Mode { get; private set; }

#if DRIFTR_EXPERIMENTAL_CAPACITY
    internal void SimulateMode(PolicyMode mode) => Mode = mode;
#endif
    public PolicyEngine Engine { get; }
    public ShadowPolicySink Sink { get; } = new();
}

#if DRIFTR_EXPERIMENTAL_CAPACITY || DRIFTR_OWNER_PREVIEW
/// <summary>
/// Phase 5E.2 experimental lane: its engine runs with adapter execution and its commands reach real (synthetic) browsers
/// through <see cref="Experimental.MemoryTargetAdapter"/>. Exists only in the experimental build and only once a probe
/// has armed it. Policy decisions (engine) and adapter outcomes are recorded separately.
/// </summary>
public sealed class ExperimentalPolicyLane
{
    public const int TransitionCapacity = 128;
    private readonly ActualTransition[] _transitions = new ActualTransition[TransitionCapacity];
    private int _start, _count;

    internal ExperimentalPolicyLane(PolicyEngine engine, Experimental.MemoryTargetAdapter adapter, PolicyMode mode)
    {
        Engine = engine;
        Adapter = adapter;
        Mode = mode;
    }

    public PolicyEngine Engine { get; }
    public Experimental.MemoryTargetAdapter Adapter { get; }
    public PolicyMode Mode { get; internal set; }
    public bool Disabled { get; internal set; }
    internal bool EmergencyLatched { get; set; }

    /// <summary>Bounded record of actual transitions with their latencies, oldest first.</summary>
    public IReadOnlyList<ActualTransition> Transitions
    {
        get
        {
            var items = new ActualTransition[_count];
            for (int index = 0; index < _count; index++) items[index] = _transitions[(_start + index) % TransitionCapacity];
            return items;
        }
    }

    internal void Observe(PolicyCommand command, PolicyAck ack, PolicyEventKind trigger, TimeSpan sinceEvent, TimeSpan execute, TimeSpan at)
    {
        var record = new ActualTransition(command.SessionOrdinal, command.SessionId, command.Target, command.Reason, command.Safety, trigger,
            ack.Outcome, ack.FailureType, Math.Round(sinceEvent.TotalMicroseconds, 1), Math.Round(execute.TotalMicroseconds, 1), at);
        if (_count < TransitionCapacity) { _transitions[(_start + _count) % TransitionCapacity] = record; _count++; }
        else { _transitions[_start] = record; _start = (_start + 1) % TransitionCapacity; }
    }
}

/// <summary>
/// One actual transition. <see cref="EventToConfirmedMicroseconds"/> runs from the start of the evaluation the triggering
/// event caused (a presence change, tick, sample or configuration change) to the read-back confirmation (or refusal).
/// </summary>
public sealed record ActualTransition(
    int SessionOrdinal, Guid SessionId, MemoryTarget Requested, PolicyReason Reason, bool Safety, PolicyEventKind Trigger,
    PolicyOutcome Outcome, string? Failure, double EventToConfirmedMicroseconds, double ExecuteMicroseconds, TimeSpan At);
#endif

/// <summary>
/// DRIFTR 2.0 Phase 5E.1 shadow-mode policy service. It consumes the existing monitor's feed (no sampler, no timer) and
/// the authoritative session events, evaluates one engine per simulated mode, and records the commands through
/// <see cref="ShadowPolicySink"/>. A live adapter lane is restricted to the isolated probe or authenticated owner preview. Dispatcher-affine:
/// every handler runs on the thread that raises the feed and session events.
/// </summary>
public sealed class ResourcePolicyService : IDisposable
{
    public static ImmutableArray<PolicyMode> SimulatedModes { get; } = [PolicyMode.Performance, PolicyMode.Balanced, PolicyMode.Conservative];

    private readonly IResourceSnapshotFeed _feed;
    private readonly IPolicySessionSource _sessions;
    private readonly IPolicyClock _clock;
    private readonly ResourcePolicyParameters _parameters;
    private readonly ShadowPolicyLane[] _lanes;
    private EventHandler? _changed;
    private bool _attached, _disposed;
    private long _evaluations, _allocatedTotal, _allocatedMax, _faults;
    private TimeSpan _costTotal, _costMax;
    private string? _lastFaultType;

    public ResourcePolicyService(IResourceSnapshotFeed feed, IPolicySessionSource sessions, IPolicyClock clock,
        ResourcePolicyParameters? parameters = null)
    {
        _feed = feed;
        _sessions = sessions;
        _clock = clock;
        _parameters = parameters ?? ResourcePolicyParameters.Default;
        _parameters.Validate();
        _lanes = SimulatedModes.Select(mode => new ShadowPolicyLane(mode, _parameters)).ToArray();
    }

    public ResourceControlPreferences Preferences { get; private set; } = ResourceControlPreferences.Default;
    public PolicyMode ConfiguredMode => Preferences.Mode;

    public void ApplyPreferences(ResourceControlPreferences preferences)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Preferences = preferences.IsValid ? preferences : ResourceControlPreferences.Default;
#if DRIFTR_EXPERIMENTAL_CAPACITY || DRIFTR_OWNER_PREVIEW
        if (_live is { } live)
        {
            live.Mode = Preferences.Mode;
            if (Preferences.Disabled)
            {
                live.EmergencyLatched = true;
                live.Adapter.Disarm();
            }
            live.Disabled = live.EmergencyLatched || Preferences.Disabled;
        }
#endif
        Evaluate(PolicyEventKind.Configuration, null);
    }

    /// <summary>Only adapter-enabled builds can provide a view backed by actual adapter acknowledgements.</summary>
    public PolicyEngineView? ActualView
    {
        get
        {
#if DRIFTR_EXPERIMENTAL_CAPACITY || DRIFTR_OWNER_PREVIEW
            return _live?.Engine.View();
#else
            return null;
#endif
        }
    }

    public (int Running, int Visible, int Background) SessionCounts()
    {
        IReadOnlyList<PolicySessionFact> facts = _sessions.Current();
        int running = facts.Count(session => session.State == SessionState.Running);
        int visible = facts.Count(session => session.State == SessionState.Running &&
            (session.Presence == SessionPresence.Visible || session.PoppedOut));
        return (running, visible, running - visible);
    }

    public PhysicalPressureLevel PhysicalPressure => _lanes[0].Engine.PhysicalLevel;

    public bool IsEmergencyLatched
    {
        get
        {
#if DRIFTR_EXPERIMENTAL_CAPACITY || DRIFTR_OWNER_PREVIEW
            return _live?.EmergencyLatched == true;
#else
            return false;
#endif
        }
    }
    /// <summary>O7 override. No control sets it in Phase 5E.1; the engine supports it and the tests exercise it.</summary>
    public bool OptimizationDisabled { get; private set; }
    public ResourcePolicyParameters Parameters => _parameters;
    public IReadOnlyList<ShadowPolicyLane> Lanes => _lanes;
    public bool IsAttached => _attached;
    public bool IsDisposed => _disposed;
    public long Evaluations => _evaluations;
    public TimeSpan MeanEvaluationCost => _evaluations == 0 ? TimeSpan.Zero : _costTotal / _evaluations;
    public TimeSpan MaxEvaluationCost => _costMax;
    public long MeanAllocatedBytes => _evaluations == 0 ? 0 : _allocatedTotal / _evaluations;
    public long MaxAllocatedBytes => _allocatedMax;
    public long Faults => _faults;
    public string? LastFaultType => _lastFaultType;

    /// <summary>Raised after every evaluation, on the dispatcher.</summary>
    public event EventHandler? Changed { add => _changed += value; remove => _changed -= value; }
    internal int ChangedSubscribers => _changed?.GetInvocationList().Length ?? 0;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_attached) return;
        _feed.Sampled += OnSampled;
        _feed.Ticked += OnTicked;
        _sessions.Changed += OnSessionsChanged;
        _attached = true;
        Evaluate(PolicyEventKind.Lifecycle, null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_attached)
        {
            _feed.Sampled -= OnSampled;
            _feed.Ticked -= OnTicked;
            _sessions.Changed -= OnSessionsChanged;
            _attached = false;
        }
        TimeSpan now = _clock.Now;
        foreach (ShadowPolicyLane lane in _lanes)
            lane.Engine.Evaluate(new PolicyInput(now, PolicyEventKind.Shutdown, lane.Mode, OptimizationDisabled, false, []));
#if DRIFTR_EXPERIMENTAL_CAPACITY || DRIFTR_OWNER_PREVIEW
        if (_live is not null)
        {
            // Shutdown: no further command; the browsers are about to exit, so nothing is restored either.
            _live.Adapter.Disarm();
            _live.Engine.Evaluate(new PolicyInput(now, PolicyEventKind.Shutdown, _live.Mode, true, false, []));
        }
#endif
        _disposed = true;
        _changed = null;
    }

    private void OnSampled(object? sender, ResourceSnapshot snapshot) =>
        Evaluate(PolicyEventKind.Sample, PolicyObservations.FromSnapshot(snapshot, _parameters));

    private void OnTicked(object? sender, EventArgs e) => Evaluate(PolicyEventKind.Tick, null);

    // Raised from inside session transitions: a policy defect must never propagate into the lifecycle.
    private void OnSessionsChanged(object? sender, EventArgs e) => Evaluate(PolicyEventKind.Lifecycle, null);

    private void Evaluate(PolicyEventKind kind, PolicySample? sample)
    {
        if (_disposed || !_attached) return;
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        try
        {
#if DRIFTR_EXPERIMENTAL_CAPACITY
            if (sample is not null && InjectedPressure is PhysicalPressureLevel injected) sample = sample with { Physical = injected };
            if (sample is { ApplicationRamBytes: not null } && InjectedApplicationRam is long fixtureRam)
                sample = sample with { ApplicationRamBytes = fixtureRam };
#endif
            IReadOnlyList<PolicySessionFact> facts = _sessions.Current();
            bool minimized = _sessions.ApplicationMinimized;
            TimeSpan now = _clock.Now;
#if DRIFTR_EXPERIMENTAL_CAPACITY || DRIFTR_OWNER_PREVIEW
            // The actual lane runs first: a safety restoration reaches the browser before any shadow bookkeeping.
            if (_live is not null)
            {
                // Contained separately, so a fault in the actual lane never stops the shadow lanes (and vice versa).
                try { EvaluateLive(kind, facts, minimized, now, sample, started); }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _faults++;
                    _lastFaultType = exception.GetType().Name;
                }
            }
#endif
            foreach (ShadowPolicyLane lane in _lanes)
            {
                PolicyEvaluation evaluation = lane.Engine.Evaluate(
                    new PolicyInput(now, kind, lane.Mode, OptimizationDisabled, minimized, facts, sample, Preferences.BudgetBytes));
                if (evaluation.Commands.IsEmpty) continue;
                var queue = new Queue<PolicyCommand>(evaluation.Commands);
                while (queue.Count > 0)
                {
                    PolicyCommand command = queue.Dequeue();
                    if (lane.Sink.Execute(command) is not PolicyAck ack) continue;
                    foreach (PolicyCommand followUp in lane.Engine.Acknowledge(ack, now).Commands) queue.Enqueue(followUp);
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Contained and counted (type name only). Shadow decisions have no effect, so nothing else is at risk.
            _faults++;
            _lastFaultType = exception.GetType().Name;
        }
        TimeSpan cost = Stopwatch.GetElapsedTime(started);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        _evaluations++;
        _costTotal += cost;
        if (cost > _costMax) _costMax = cost;
        _allocatedTotal += allocated;
        if (allocated > _allocatedMax) _allocatedMax = allocated;
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        if (_changed is null) return;
        foreach (EventHandler handler in _changed.GetInvocationList().Cast<EventHandler>())
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _faults++;
                _lastFaultType = exception.GetType().Name;
            }
        }
    }

#if DRIFTR_EXPERIMENTAL_CAPACITY || DRIFTR_OWNER_PREVIEW
    private ExperimentalPolicyLane? _live;

    /// <summary>Experimental fixture only (Phase 5E.2): the lane whose commands reach real browsers, or null.</summary>
    internal ExperimentalPolicyLane? LiveLane => _live;

    /// <summary>
    /// Experimental fixture only (Phase 5E.2): adds a fourth lane whose engine runs with adapter execution and whose
    /// commands go to <paramref name="adapter"/>. The three shadow lanes are unchanged. It can be armed once per process.
    /// </summary>
#if DRIFTR_EXPERIMENTAL_CAPACITY
    internal ExperimentalPolicyLane ArmExperimentalAdapter(Func<PolicyEngine, Experimental.MemoryTargetAdapter> createAdapter, PolicyMode mode) =>
        ArmAdapter(createAdapter, mode);
#endif

#if DRIFTR_OWNER_PREVIEW
    internal void ArmOwnerPreviewAdapter(Func<PolicyEngine, Experimental.MemoryTargetAdapter> createAdapter) =>
        ArmAdapter(createAdapter, ConfiguredMode);

    internal bool OwnerPreviewAuthorized => _live?.Adapter.AuthorizationAvailable == true;
    internal bool OwnerPreviewConsent { get; private set; }
    internal (OwnerPreviewInactiveReason Reason, DateTimeOffset At)? OwnerPreviewInactivity { get; private set; }

    internal void SetOwnerPreviewConsent(bool consent, OwnerPreviewInactiveReason reason = OwnerPreviewInactiveReason.OptedOut)
    {
        if (!consent) RecordOwnerPreviewInactivity(reason);
        else if (OwnerPreviewAuthorized && !OptimizationDisabled && !Preferences.Disabled && !IsEmergencyLatched)
        {
            OwnerPreviewConsent = true;
            OwnerPreviewInactivity = null;
        }
        ReevaluateOwnerPreview();
    }

    internal void ReevaluateOwnerPreview(OwnerPreviewInactiveReason? reason = null)
    {
        if (reason is { } inactive) RecordOwnerPreviewInactivity(inactive);
        Evaluate(PolicyEventKind.Configuration, null);
    }

    private void RecordOwnerPreviewInactivity(OwnerPreviewInactiveReason reason)
    {
        if (OwnerPreviewConsent || OwnerPreviewInactivity is null)
            OwnerPreviewInactivity = (reason, DateTimeOffset.UtcNow);
        OwnerPreviewConsent = false;
    }
#endif

    private ExperimentalPolicyLane ArmAdapter(Func<PolicyEngine, Experimental.MemoryTargetAdapter> createAdapter, PolicyMode mode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_live is not null) throw new InvalidOperationException("The experimental adapter lane is already armed.");
        var engine = new PolicyEngine(PolicyExecution.Adapter, _parameters);
        Experimental.MemoryTargetAdapter adapter = createAdapter(engine);
        if (adapter.Execution != PolicyExecution.Adapter) throw new InvalidOperationException("Only the memory-target adapter can be armed.");
        _live = new ExperimentalPolicyLane(engine, adapter, mode);
        if (Preferences.Disabled) ApplyPreferences(Preferences);
        else Evaluate(PolicyEventKind.Configuration, null);
        return _live;
    }

#if DRIFTR_EXPERIMENTAL_CAPACITY
    /// <summary>Experimental fixture only: the actual lane's mode (Performance, Balanced or Conservative).</summary>
    internal void SetLiveMode(PolicyMode mode)
    {
        if (_live is null) throw new InvalidOperationException("No experimental adapter lane is armed.");
        _live.Mode = mode;
        Evaluate(PolicyEventKind.Configuration, null);
    }

    /// <summary>
    /// Experimental fixture only: the explicit recovery from the automatic failure lockout (the engine's
    /// <see cref="PolicyEngine.ClearLockout"/>, a future owner action). Never called automatically.
    /// </summary>
    internal void ClearLiveLockout()
    {
        if (_live is null) throw new InvalidOperationException("No experimental adapter lane is armed.");
        _live.Engine.ClearLockout(_clock.Now);
        Evaluate(PolicyEventKind.Configuration, null);
    }

    /// <summary>
    /// Experimental emergency disable: the adapter refuses every further Low at once; the engine's disable override
    /// advances the mode epoch (invalidating any Low decided earlier) and requests Normal for every session it has at Low
    /// or unresolved, with verified identity; then every live browser is read back (no write) and anything not confirmed
    /// Normal is reported as unresolved. Irreversible for the run.
    /// </summary>
    internal Experimental.EmergencyReport EmergencyDisable(Experimental.IMemoryTargetDirectory directory)
    {
        if (_live is null) throw new InvalidOperationException("No experimental adapter lane is armed.");
        _live.Adapter.Disarm();
        long normalsBefore = _live.Engine.View().Counters.NormalCommands;
        long appliedBefore = _live.Adapter.NormalApplied;
        _live.EmergencyLatched = _live.Disabled = true;
        Evaluate(PolicyEventKind.Configuration, null);
        PolicyEngineView view = _live.Engine.View();
        var audit = ImmutableArray.CreateBuilder<Experimental.EmergencyAuditRow>();
        foreach (SessionPolicyView session in view.Sessions)
        {
            MemoryTarget? readBack = null;
            if (session.State == SessionState.Running && directory.Find(session.ProfileId) is { } browser && browser.SessionId == session.SessionId)
            {
                try { readBack = browser.Read(); }
                catch (Exception exception) when (exception is not OutOfMemoryException) { readBack = null; }
            }
            bool unresolved = session.State == SessionState.Running && (readBack != MemoryTarget.Normal || session.RestoreUnresolved);
            audit.Add(new Experimental.EmergencyAuditRow(session.Ordinal, session.Desired, session.Confirmed, readBack, unresolved));
        }
        return new Experimental.EmergencyReport((int)(view.Counters.NormalCommands - normalsBefore),
            (int)(_live.Adapter.NormalApplied - appliedBefore), audit.ToImmutable());
    }

#endif

    private void EvaluateLive(PolicyEventKind kind, IReadOnlyList<PolicySessionFact> facts, bool minimized, TimeSpan now,
        PolicySample? sample, long started)
    {
        ExperimentalPolicyLane live = _live!;
#if DRIFTR_OWNER_PREVIEW
        if (live.EmergencyLatched && OwnerPreviewConsent)
            RecordOwnerPreviewInactivity(OwnerPreviewInactiveReason.Emergency);
        else if (!OwnerPreviewAuthorized && OwnerPreviewConsent)
            RecordOwnerPreviewInactivity(OwnerPreviewInactiveReason.LeaseExpired);
        live.Disabled = live.EmergencyLatched || Preferences.Disabled || !OwnerPreviewConsent;
#endif
        PolicyEvaluation evaluation = live.Engine.Evaluate(new PolicyInput(now, kind, live.Mode, live.Disabled, minimized, facts, sample, Preferences.BudgetBytes));
        if (evaluation.Commands.IsEmpty) return;
        var queue = new Queue<PolicyCommand>(evaluation.Commands);
        while (queue.Count > 0)
        {
            PolicyCommand command = queue.Dequeue();
            long requested = Stopwatch.GetTimestamp();
            PolicyAck? ack = live.Adapter.Execute(command);
            if (ack is null) continue;
            live.Observe(command, ack, kind, Stopwatch.GetElapsedTime(started), Stopwatch.GetElapsedTime(requested), now);
            foreach (PolicyCommand followUp in live.Engine.Acknowledge(ack, _clock.Now).Commands) queue.Enqueue(followUp);
        }
    }

#if DRIFTR_EXPERIMENTAL_CAPACITY
    /// <summary>Experimental fixture only: replaces the physical level of every snapshot. Never creates real pressure.</summary>
    internal PhysicalPressureLevel? InjectedPressure { get; set; }

    // Short isolated fixture only. Substitutes the value of complete readings without allocating memory.
    internal long? InjectedApplicationRam { get; set; }

    /// <summary>Experimental fixture only: changes one lane's simulated mode (exercises mode transitions at runtime).</summary>
    internal void SimulateMode(int lane, PolicyMode mode)
    {
        _lanes[lane].SimulateMode(mode);
        Evaluate(PolicyEventKind.Configuration, null);
    }

    /// <summary>Experimental fixture only: the O7 override, which no product control can reach in Phase 5E.1.</summary>
    internal void SimulateDisabled(bool disabled)
    {
        OptimizationDisabled = disabled;
        Evaluate(PolicyEventKind.Configuration, null);
    }
#endif
#endif
}
