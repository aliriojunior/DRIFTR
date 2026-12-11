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


/// <summary>
/// DRIFTR 2.0 Phase 5E.1 shadow-mode policy service. It consumes the existing monitor's feed (no sampler, no timer) and
/// the authoritative session events, evaluates one engine per simulated mode, and records the commands through
/// <see cref="ShadowPolicySink"/>. A live adapter lane is restricted to the isolated probe or authenticated owner preview. Dispatcher-affine:
/// every handler runs on the thread that raises the feed and session events.
/// </summary>
public sealed partial class ResourcePolicyService : IDisposable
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
        ApplyLivePreferences();
        Evaluate(PolicyEventKind.Configuration, null);
    }

    /// <summary>Only adapter-enabled builds can provide a view backed by actual adapter acknowledgements.</summary>
    public PolicyEngineView? ActualView
    {
        get
        {
            PolicyEngineView? view = null;
            GetActualView(ref view);
            return view;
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
            bool latched = false;
            GetEmergencyLatched(ref latched);
            return latched;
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
        DisposeLive(now);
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
            InjectFixture(ref sample);
            IReadOnlyList<PolicySessionFact> facts = _sessions.Current();
            bool minimized = _sessions.ApplicationMinimized;
            TimeSpan now = _clock.Now;
            // The actual lane (adapter builds only) runs first: a safety restoration reaches the browser before any
            // shadow bookkeeping. It contains its own faults, so it never stops the shadow lanes (and vice versa).
            EvaluateLiveLane(kind, facts, minimized, now, sample, started);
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

    // Adapter hooks. This file references no adapter or owner-preview type, so it compiles in every build; the adapter
    // lane (ResourcePolicyService.Live.cs) and the owner preview's authorization (ResourcePolicyService.OwnerPreview.cs)
    // implement them only in the builds that include those files. Unimplemented hooks compile to nothing.
    partial void ApplyLivePreferences();
    partial void GetActualView(ref PolicyEngineView? view);
    partial void GetEmergencyLatched(ref bool latched);
    partial void DisposeLive(TimeSpan now);
    partial void InjectFixture(ref PolicySample? sample);
    partial void EvaluateLiveLane(PolicyEventKind kind, IReadOnlyList<PolicySessionFact> facts, bool minimized, TimeSpan now,
        PolicySample? sample, long started);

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

}
