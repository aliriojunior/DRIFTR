using System.Collections.Immutable;
using System.Diagnostics;
using PokeQuad.Sessions;

namespace PokeQuad.Resources.Policy;

/// <summary>
/// The adapter lane (the class keeps its Phase 5E.2 name): its engine runs with adapter execution and its commands reach
/// live browsers through <see cref="Experimental.MemoryTargetAdapter"/>. DRIFTR 2.1 arms it for every plan at startup;
/// it follows the saved mode, so with Performance (the default) it never lowers anything. Policy decisions (engine) and
/// adapter outcomes are recorded separately.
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

/// <summary>
/// The adapter lane of <see cref="ResourcePolicyService"/>. Public builds arm it with <see cref="ArmMemoryOptimization"/>
/// (opt-in through the saved mode); private builds arm it through their own partial files.
/// </summary>
public sealed partial class ResourcePolicyService
{
    private ExperimentalPolicyLane? _live;

    /// <summary>The lane whose commands reach live browsers, or null when it could not be armed.</summary>
    internal ExperimentalPolicyLane? LiveLane => _live;

    /// <summary>Whether memory optimization was armed for this run (false: unavailable, nothing can be lowered).</summary>
    public bool MemoryOptimizationAvailable => _live is not null;

    /// <summary>
    /// The public opt-in as the adapter re-reads it at every Low write: a mode other than Performance, saved by the
    /// user, with no emergency disable. Independent of the engine's own rules (defence in depth).
    /// </summary>
    internal bool LowAllowedByPreferences =>
        !_disposed && Preferences is { IsValid: true, Disabled: false } preferences && preferences.Mode != PolicyMode.Performance &&
        !IsEmergencyLatched && !OptimizationDisabled;

    /// <summary>
    /// DRIFTR 2.1: arms the public adapter lane once, in the saved mode. No server, licence or plan is consulted: the
    /// user's saved mode is the only switch, and Performance (the default) never lowers a session.
    /// </summary>
    internal ExperimentalPolicyLane ArmMemoryOptimization(Func<PolicyEngine, Experimental.MemoryTargetAdapter> createAdapter) =>
        ArmAdapter(createAdapter, Preferences.Mode);

    partial void ApplyLivePreferences()
    {
        if (_live is not { } live) return;
        live.Mode = Preferences.Mode;
        if (Preferences.Disabled)
        {
            live.EmergencyLatched = true;
            live.Adapter.Disarm();
        }
        live.Disabled = live.EmergencyLatched || Preferences.Disabled;
    }

    partial void GetActualView(ref PolicyEngineView? view) => view = _live?.Engine.View();

    partial void GetEmergencyLatched(ref bool latched) => latched = _live?.EmergencyLatched == true;

    partial void DisposeLive(TimeSpan now)
    {
        if (_live is null) return;
        // Shutdown: no further command; the browsers are about to exit, so nothing is restored either.
        _live.Adapter.Disarm();
        _live.Engine.Evaluate(new PolicyInput(now, PolicyEventKind.Shutdown, _live.Mode, true, false, []));
    }

    partial void EvaluateLiveLane(PolicyEventKind kind, IReadOnlyList<PolicySessionFact> facts, bool minimized, TimeSpan now,
        PolicySample? sample, long started)
    {
        if (_live is null) return;
        try { EvaluateLive(kind, facts, minimized, now, sample, started); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _faults++;
            _lastFaultType = exception.GetType().Name;
        }
    }

    /// <summary>A private build's additional gate (the owner preview's lease and consent); public builds have none.</summary>
    partial void BeforeLiveEvaluation(ExperimentalPolicyLane live);

    /// <summary>
    /// Experimental fixture only (Phase 5E.2): adds a fourth lane whose engine runs with adapter execution and whose
    /// commands go to <paramref name="adapter"/>. The three shadow lanes are unchanged. It can be armed once per process.
    /// </summary>
#if DRIFTR_EXPERIMENTAL_CAPACITY
    internal ExperimentalPolicyLane ArmExperimentalAdapter(Func<PolicyEngine, Experimental.MemoryTargetAdapter> createAdapter, PolicyMode mode) =>
        ArmAdapter(createAdapter, mode);
#endif

    private ExperimentalPolicyLane ArmAdapter(Func<PolicyEngine, Experimental.MemoryTargetAdapter> createAdapter, PolicyMode mode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_live is not null) throw new InvalidOperationException("The adapter lane is already armed.");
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
        BeforeLiveEvaluation(live);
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

    partial void InjectFixture(ref PolicySample? sample)
    {
        if (sample is not null && InjectedPressure is PhysicalPressureLevel injected) sample = sample with { Physical = injected };
        if (sample is { ApplicationRamBytes: not null } && InjectedApplicationRam is long fixtureRam)
            sample = sample with { ApplicationRamBytes = fixtureRam };
    }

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
}
