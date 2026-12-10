using System.Collections.Immutable;
using PokeQuad.Sessions;

namespace PokeQuad.Resources.Policy;

/// <summary>Policy state of one session generation (one <see cref="SessionHandle.Id"/>). Holds no browser reference.</summary>
internal sealed class SessionPolicyRecord
{
    public required int Ordinal { get; init; }
    public required string ProfileId { get; init; }
    public required Guid SessionId { get; init; }
    public Guid? EnvironmentId;
    public SessionState State = SessionState.Starting;
    public SessionPresence Presence = SessionPresence.Background;
    public bool PoppedOut;
    public TimeSpan? BackgroundSince;
    public BrowserIdentity? Browser;
    public IdentityStatus Identity = IdentityStatus.Unverified;
    public TimeSpan? IdentityConfirmedAt;
    public MemoryTarget Desired = MemoryTarget.Normal;
    /// <summary>Null when unknown (a Normal restoration failed, timed out or went stale).</summary>
    public MemoryTarget? Confirmed = MemoryTarget.Normal;
    public TargetConfirmation ConfirmedBy = TargetConfirmation.RuntimeDefault;
    public PolicyCommand? Pending;
    public PolicyReason Reason = PolicyReason.SessionStarted;
    public PolicyReason LoggedReason = PolicyReason.None;
    public MemoryTarget LoggedDesired = MemoryTarget.Normal;
    public TimeSpan? LastLowAt;
    public int LowFailures;
    public TimeSpan? LowBlockedUntil;
    public bool LowDisabled;
    public bool Suspended;
    public bool RestoreUnresolved;
    public int RestoreAttempts;
    public TimeSpan? NextRestoreAt;
    public bool Eligible;
    public long Seen;

    public MemoryTarget? Effective => Pending?.Target ?? Confirmed;
    public bool IsBackground => State == SessionState.Running && Presence == SessionPresence.Background && !PoppedOut;
}

/// <summary>
/// DRIFTR 2.0 Phase 5E.1 deterministic resource policy engine. No WebView2, WPF, clock, timer, thread, file or network
/// dependency: every input, including monotonic time, arrives in <see cref="PolicyInput"/>, and the same input sequence
/// always produces the same commands, state and history. Not thread-safe; the service calls it on one dispatcher.
/// <para>Layers: input sync (<see cref="Evaluate"/>), decision (<c>Want</c>), emission gates (cooldown, stagger,
/// retry), safety validation (<see cref="Validate"/>) and acknowledgement handling (<see cref="Acknowledge"/>).
/// A command that fails validation is never emitted, is counted as an invariant violation, and engages the lockout.</para>
/// </summary>
public sealed class PolicyEngine
{
    private readonly ResourcePolicyParameters _p;
    private readonly PressureTracker _pressure;
    private readonly PressureTracker _budget;
    private long? _budgetBytes;
    private PolicyReason _budgetExit;
    private readonly Dictionary<string, SessionPolicyRecord> _byProfile = new(StringComparer.Ordinal);
    private readonly List<SessionPolicyRecord> _ordered = [];
    private readonly PolicyDecisionRecord[] _history;
    private readonly Queue<TimeSpan> _recentFailures = new();
    private int _historyStart, _historyCount;
    private long _sequence;
    private PolicyMode _mode = PolicyMode.Performance;
    private long _epoch;
    private bool _disabled, _lockedOut, _apiUnsupported, _shutdown, _minimized, _started;
    private TimeSpan _now;
    private DateTimeOffset? _lastMeasuredAt;
    private int _outOfOrderRun;
    private TimeSpan? _lastLowAt, _lastOrdinaryRestoreAt, _lastEpisodeExitAt;
    private long _nextCommandId;
    private int _nextOrdinal;
    private long _evaluations, _lowCommands, _normalCommands, _safetyRestores, _simulated, _applied, _stale, _failed,
        _unsupported, _suspended, _timeouts, _ignoredAcks, _duplicates, _outOfOrder, _clockRegressions, _violations, _dropped;

    public PolicyEngine(PolicyExecution execution, ResourcePolicyParameters? parameters = null)
    {
        _p = parameters ?? ResourcePolicyParameters.Default;
        _p.Validate();
        Execution = execution;
        _pressure = new PressureTracker(_p);
        _budget = new PressureTracker(_p);
        _history = new PolicyDecisionRecord[_p.HistoryCapacity];
    }

    public PolicyExecution Execution { get; }
    public ResourcePolicyParameters Parameters => _p;
    public PolicyMode Mode => _mode;
    internal PhysicalPressureLevel PhysicalLevel => _pressure.Level;
    public long ModeEpoch => _epoch;
    public bool IsShutDown => _shutdown;
    public bool IsLockedOut => _lockedOut;
    public int TrackedSessions => _ordered.Count;

    /// <summary>The bounded decision history, oldest first.</summary>
    public IReadOnlyList<PolicyDecisionRecord> History
    {
        get
        {
            var items = new PolicyDecisionRecord[_historyCount];
            for (int index = 0; index < _historyCount; index++) items[index] = _history[(_historyStart + index) % _history.Length];
            return items;
        }
    }

    // ------------------------------------------------------------------ evaluation

    public PolicyEvaluation Evaluate(PolicyInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (_shutdown) return PolicyEvaluation.Empty;
        TimeSpan now = AdvanceClock(input.Now);
        _evaluations++;
        if (input.Event == PolicyEventKind.Shutdown)
        {
            ShutDown(now);
            return PolicyEvaluation.Empty;
        }
        _minimized = input.ApplicationMinimized;   // recorded only: minimizing DRIFTR never changes a decision (D5, O8)
        Configure(input.Mode, input.OptimizationDisabled, input.BudgetBytes, now);
        ExpireAcknowledgements(now);
        SyncSessions(input.Sessions, now);
        if (input.Sample is not null) AcceptSample(input.Sample, now);
        PolicyReason transition = _pressure.Advance(now);
        if (transition == PolicyReason.PressureEpisodeEnded) _lastEpisodeExitAt = now;
        if (transition != PolicyReason.None) Log(now, 0, transition);
        if (_budgetBytes.HasValue && _budget.Advance(now) == PolicyReason.PressureEpisodeEnded)
            _budgetExit = _budget.LastExit == PolicyReason.PressureRecovered
                ? PolicyReason.BudgetRecovered : PolicyReason.BudgetMeasurementExpired;
        ImmutableArray<PolicyCommand>.Builder? commands = null;
        Decide(now, ref commands);
        // A validation failure engages the lockout mid-pass; a second pass restores the sessions already visited.
        if (_lockedOut && _ordered.Any(record => record.State == SessionState.Running && record.Effective != MemoryTarget.Normal &&
                                                 !record.RestoreUnresolved))
            Decide(now, ref commands);
        return commands is null ? PolicyEvaluation.Empty : new PolicyEvaluation(commands.ToImmutable());
    }

    /// <summary>
    /// Applies one acknowledgement. Unknown, superseded or late acknowledgements are ignored and counted. When the result
    /// engages the lockout or reveals an unsupported runtime, the safety restorations it requires are returned at once
    /// (they never wait for the next snapshot).
    /// </summary>
    public PolicyEvaluation Acknowledge(PolicyAck ack, TimeSpan now)
    {
        ArgumentNullException.ThrowIfNull(ack);
        if (_shutdown) { _ignoredAcks++; return PolicyEvaluation.Empty; }
        now = AdvanceClock(now);
        SessionPolicyRecord? record = null;
        foreach (SessionPolicyRecord candidate in _ordered)
            if (candidate.Pending?.CommandId == ack.CommandId) { record = candidate; break; }
        if (record is null)
        {
            _ignoredAcks++;
            Log(now, 0, PolicyReason.AcknowledgementIgnored, outcome: ack.Outcome);
            return PolicyEvaluation.Empty;
        }
        bool locked = _lockedOut, unsupported = _apiUnsupported;
        PolicyCommand command = record.Pending!;
        Resolve(record, command, ack.Outcome, ack.FailureType, now);
        bool verifyNormal = command.Target == MemoryTarget.Low && ack.TargetUncertain;
        if (verifyNormal) MarkTargetUnknown(record);
        if (!verifyNormal && _lockedOut == locked && _apiUnsupported == unsupported) return PolicyEvaluation.Empty;
        ImmutableArray<PolicyCommand>.Builder? commands = null;
        Decide(now, ref commands);
        return commands is null ? PolicyEvaluation.Empty : new PolicyEvaluation(commands.ToImmutable());
    }

    /// <summary>Explicit recovery from the automatic lockout (a future user action). Never automatic.</summary>
    public void ClearLockout(TimeSpan now)
    {
        if (_shutdown || !_lockedOut) return;
        now = AdvanceClock(now);
        _lockedOut = false;
        _recentFailures.Clear();
        _epoch++;
        Log(now, 0, PolicyReason.LockoutCleared);
    }

    // ------------------------------------------------------------------ input sync

    private TimeSpan AdvanceClock(TimeSpan now)
    {
        if (!_started) { _started = true; _now = now; return now; }
        if (now < _now)
        {
            // A monotonic clock never goes back. If it does, time stands still: nothing can become due early.
            _clockRegressions++;
            Log(_now, 0, PolicyReason.ClockRegression);
            return _now;
        }
        _now = now;
        return now;
    }

    private void Configure(PolicyMode mode, bool disabled, long? budgetBytes, TimeSpan now)
    {
        if (!Enum.IsDefined(mode)) mode = PolicyMode.Performance;
        if (budgetBytes is <= 0) budgetBytes = null;
        if (mode == _mode && disabled == _disabled && budgetBytes == _budgetBytes) return;
        _budget.Reset();
        _budgetExit = PolicyReason.None;
        _mode = mode;
        _disabled = disabled;
        _budgetBytes = budgetBytes;
        _epoch++;
        Log(now, 0, disabled ? PolicyReason.OptimizationDisabled : PolicyReason.ModeChanged);
        foreach (SessionPolicyRecord record in _ordered)
        {
            // The old Low may already have reached the browser. Require an acknowledged Normal before a fresh Low.
            if (record.Pending?.Target != MemoryTarget.Low) continue;
            record.Pending = null;
            MarkTargetUnknown(record);
        }
    }

    private void SyncSessions(IReadOnlyList<PolicySessionFact> facts, TimeSpan now)
    {
        long stamp = _evaluations;
        bool topologyChanged = false;
        foreach (PolicySessionFact fact in facts)
        {
            if (fact is null || string.IsNullOrEmpty(fact.ProfileId)) continue;
            _byProfile.TryGetValue(fact.ProfileId, out SessionPolicyRecord? record);
            if (record is not null && (record.SessionId != fact.SessionId ||
                                       record.EnvironmentId is Guid known && fact.EnvironmentId is Guid reported && known != reported))
            {
                topologyChanged |= record.State == SessionState.Running;
                Retire(record, now, PolicyReason.GenerationReplaced);
                record = null;
            }
            if (record is null)
            {
                record = new SessionPolicyRecord { Ordinal = ++_nextOrdinal, ProfileId = fact.ProfileId, SessionId = fact.SessionId };
                _byProfile[fact.ProfileId] = record;
                _ordered.Add(record);
                Log(now, record.Ordinal, PolicyReason.SessionStarted);
            }
            topologyChanged |= record.State == SessionState.Running && record.EnvironmentId is null && fact.EnvironmentId.HasValue;
            record.EnvironmentId ??= fact.EnvironmentId;
            bool wasBackground = record.BackgroundSince is not null;
            if (fact.State != record.State)
            {
                topologyChanged |= fact.State == SessionState.Running || record.State == SessionState.Running;
                if (fact.State == SessionState.Faulted) BrowserLost(record, now);
                else if (fact.State is SessionState.Stopping or SessionState.Stopped or SessionState.Failed) record.Pending = null;
                record.State = fact.State;
            }
            record.Presence = fact.Presence;
            record.PoppedOut = fact.PoppedOut;
            bool background = record.IsBackground;
            if (background && record.BackgroundSince is null) record.BackgroundSince = now;
            else if (!background) record.BackgroundSince = null;
            if (background != wasBackground)
            {
                // A presence change is a new trigger for an unresolved restoration.
                record.RestoreAttempts = 0;
                record.NextRestoreAt = null;
            }
            record.Seen = stamp;
        }
        for (int index = _ordered.Count - 1; index >= 0; index--)
        {
            SessionPolicyRecord record = _ordered[index];
            if (record.Seen == stamp) continue;
            topologyChanged |= record.State == SessionState.Running;
            Retire(record, now, PolicyReason.SessionEnded);
        }
        if (topologyChanged && _budgetBytes.HasValue) _budget.Observe(PhysicalPressureLevel.Unknown, false, now);
    }

    private void Retire(SessionPolicyRecord record, TimeSpan now, PolicyReason reason)
    {
        // In-flight commands of a retired generation can never be acknowledged into a successor.
        record.Pending = null;
        _ordered.Remove(record);
        if (_byProfile.TryGetValue(record.ProfileId, out SessionPolicyRecord? current) && ReferenceEquals(current, record))
            _byProfile.Remove(record.ProfileId);
        Log(now, record.Ordinal, reason);
    }

    private void BrowserLost(SessionPolicyRecord record, TimeSpan now)
    {
        // The browser process exited: its level no longer exists, and a recovered browser starts at Normal.
        record.Pending = null;
        record.Browser = null;
        record.Identity = IdentityStatus.Unverified;
        record.IdentityConfirmedAt = null;
        record.Confirmed = MemoryTarget.Normal;
        record.ConfirmedBy = TargetConfirmation.RuntimeDefault;
        record.RestoreUnresolved = false;
        record.RestoreAttempts = 0;
        record.NextRestoreAt = null;
        Log(now, record.Ordinal, PolicyReason.BrowserLost);
    }

    private void AcceptSample(PolicySample sample, TimeSpan now)
    {
        if (_lastMeasuredAt is DateTimeOffset last)
        {
            if (sample.MeasuredAt == last)
            {
                _duplicates++;
                return;
            }
            if (sample.MeasuredAt < last)
            {
                _outOfOrder++;
                _outOfOrderRun++;
                if (_outOfOrderRun < _p.OutOfOrderTolerance)
                {
                    if (_outOfOrderRun == 1) Log(now, 0, PolicyReason.OutOfOrderSample);
                    return;
                }
                // Consistently older timestamps: the wall clock stepped back. Accept, but prove every run again.
                Log(now, 0, PolicyReason.ClockDiscontinuity);
                _pressure.ResetEvidence();
                _budget.ResetEvidence();
            }
        }
        _outOfOrderRun = 0;
        _lastMeasuredAt = sample.MeasuredAt;
        _pressure.Observe(sample.Physical, sample.CommitPressure, now);
        if (_budgetBytes is long budget)
        {
            long? ram = sample.ApplicationRamBytes;
            bool matches = ram is >= 0 &&
                (sample.RunningSessions is null || sample.RunningSessions == _ordered.Count(record => record.State == SessionState.Running)) &&
                _ordered.All(record => record.State != SessionState.Running ||
                sample.Sessions.TryGetValue(record.ProfileId, out ObservedSession? observed) &&
                observed.SessionId == record.SessionId && observed.EnvironmentId == record.EnvironmentId);
            PhysicalPressureLevel level = !matches ? PhysicalPressureLevel.Unknown
                : ram > budget ? PhysicalPressureLevel.Elevated
                : ram <= (decimal)budget * ResourcePolicyParameters.BudgetRecoveryPercent / 100 ? PhysicalPressureLevel.Normal
                : PhysicalPressureLevel.Band;
            _budget.Observe(level, false, now);
        }
        foreach (SessionPolicyRecord record in _ordered)
        {
            if (record.State != SessionState.Running || record.EnvironmentId is not Guid environment) continue;
            // Only a snapshot of this exact generation can confirm it; an older snapshot says nothing about it.
            if (!sample.Sessions.TryGetValue(record.ProfileId, out ObservedSession? observed) ||
                observed.SessionId != record.SessionId || observed.EnvironmentId != environment) continue;
            if (observed.Browser is not BrowserIdentity browser)
            {
                record.IdentityConfirmedAt = null;   // not confirmed now: blocks a new Low, keeps an existing one
                continue;
            }
            if (record.Browser is BrowserIdentity known && known != browser) BrowserReplaced(record, now);
            record.Browser = browser;
            record.Identity = IdentityStatus.Verified;
            record.IdentityConfirmedAt = now;
        }
    }

    private void BrowserReplaced(SessionPolicyRecord record, TimeSpan now)
    {
        // Same generation, different browser instance: the old instance's level is gone; the new one is at Normal.
        record.Pending = null;
        record.Confirmed = MemoryTarget.Normal;
        record.ConfirmedBy = TargetConfirmation.RuntimeDefault;
        record.RestoreUnresolved = false;
        record.RestoreAttempts = 0;
        record.NextRestoreAt = null;
        if (record.BackgroundSince is not null) record.BackgroundSince = now;
        Log(now, record.Ordinal, PolicyReason.BrowserReplaced);
    }

    private void ExpireAcknowledgements(TimeSpan now)
    {
        foreach (SessionPolicyRecord record in _ordered)
        {
            if (record.Pending is not PolicyCommand pending || now - pending.IssuedAt < _p.AcknowledgementTimeout) continue;
            _timeouts++;
            Resolve(record, pending, PolicyOutcome.Failed, "AcknowledgementTimeout", now);
            // Without a result the actual level is unknown: never assumed to be Normal. A Normal is asserted to resolve it.
            if (pending.Target == MemoryTarget.Low) MarkTargetUnknown(record);
        }
    }

    private bool IdentityCurrent(SessionPolicyRecord record, TimeSpan now) =>
        record.Identity == IdentityStatus.Verified && record.Browser is not null && record.EnvironmentId is not null &&
        record.IdentityConfirmedAt is TimeSpan confirmed && now - confirmed <= _p.ObservationMaxAge;

    private TimeSpan DwellFor(PolicyMode mode) =>
        mode == PolicyMode.Conservative ? _p.ConservativeBackgroundDwell : _p.BalancedBackgroundDwell;

    // ------------------------------------------------------------------ decision

    private readonly record struct Want(MemoryTarget Target, PolicyReason Reason, bool Safety, bool NoCommand = false);

    private Want WantOf(SessionPolicyRecord record, TimeSpan now)
    {
        record.Eligible = false;
        if (record.State != SessionState.Running)
            return new(MemoryTarget.Normal, record.State == SessionState.Faulted ? PolicyReason.BrowserLost : PolicyReason.NotRunning,
                Safety: false, NoCommand: true);
        if (record.PoppedOut) return new(MemoryTarget.Normal, PolicyReason.PoppedOut, Safety: true);
        if (record.Presence == SessionPresence.Visible) return new(MemoryTarget.Normal, PolicyReason.SessionVisible, Safety: true);
        if (_lockedOut) return new(MemoryTarget.Normal, PolicyReason.FailureLockout, Safety: true);
        if (_disabled) return new(MemoryTarget.Normal, PolicyReason.OptimizationDisabled, Safety: true);
        if (_mode == PolicyMode.Performance) return new(MemoryTarget.Normal, PolicyReason.ModePerformance, Safety: true);
        if (_apiUnsupported) return new(MemoryTarget.Normal, PolicyReason.ApiUnsupported, Safety: true);
        if (record.Suspended) return new(MemoryTarget.Normal, PolicyReason.Suspended, Safety: true, NoCommand: true);
        if (record.RestoreUnresolved) return new(MemoryTarget.Normal, PolicyReason.RestoreUnresolved, Safety: true);
        if (record.LowDisabled) return new(MemoryTarget.Normal, PolicyReason.SessionFailureLimit, Safety: true);

        bool low = record.Effective == MemoryTarget.Low;
        bool identity = IdentityCurrent(record, now);
        record.Eligible = identity || low;
        TimeSpan dwell = now - (record.BackgroundSince ?? now);

        if (_mode == PolicyMode.Conservative)
        {
            if (low) return new(MemoryTarget.Low, PolicyReason.BackgroundDwellElapsed, false);
            if (!identity) return new(MemoryTarget.Normal, PolicyReason.IdentityUnverified, false);
            if (record.LowBlockedUntil > now) return new(MemoryTarget.Normal, PolicyReason.FailureBackoff, false);
            if (dwell < _p.ConservativeBackgroundDwell) return new(MemoryTarget.Normal, PolicyReason.DwellPending, false);
            return new(MemoryTarget.Low, PolicyReason.BackgroundDwellElapsed, false);
        }

        // An established episode can hold confirmed Low targets through recovery or a coverage gap.
        bool physicalTrigger = _pressure.EpisodeActive && _pressure.Level == PhysicalPressureLevel.Elevated;
        bool budgetTrigger = _budget.EpisodeActive && _budget.HasSustainedElevation(now);
        if (record.Pending is { Target: MemoryTarget.Low } && !physicalTrigger && !budgetTrigger && _budgetBytes.HasValue)
            return new(MemoryTarget.Normal, PolicyReason.ModeRuleNoLongerHolds, Safety: true);
        if (low)
        {
            if (_pressure.EpisodeActive) return new(MemoryTarget.Low, PolicyReason.SustainedPhysicalPressure, false);
            if (_budget.EpisodeActive) return new(MemoryTarget.Low, PolicyReason.SustainedBudgetExceedance, false);
            bool endedSinceLow = _lastEpisodeExitAt is TimeSpan exit && record.LastLowAt is TimeSpan lowAt && exit >= lowAt;
            PolicyReason why = endedSinceLow ? _pressure.LastExit : _budgetExit;
            return new(MemoryTarget.Normal, why == PolicyReason.None ? PolicyReason.ModeRuleNoLongerHolds : why, false);
        }
        if (!physicalTrigger && !budgetTrigger)
        {
            PolicyReason why = !_pressure.Known ? PolicyReason.PressureUnknown
                : _pressure.CommitWarning ? PolicyReason.CommitOnlyPressure : PolicyReason.PressureNotSustained;
            return new(MemoryTarget.Normal, why, false);
        }
        if (!identity) return new(MemoryTarget.Normal, PolicyReason.IdentityUnverified, false);
        if (record.LowBlockedUntil > now) return new(MemoryTarget.Normal, PolicyReason.FailureBackoff, false);
        if (dwell < _p.BalancedBackgroundDwell) return new(MemoryTarget.Normal, PolicyReason.DwellPending, false);
        return new(MemoryTarget.Low, physicalTrigger ? PolicyReason.SustainedPhysicalPressure : PolicyReason.SustainedBudgetExceedance, false);
    }

    private void Decide(TimeSpan now, ref ImmutableArray<PolicyCommand>.Builder? commands)
    {
        bool lowEmitted = false, ordinaryEmitted = false;
        // Emission never adds or removes records, so the list can be walked directly (no per-evaluation copy).
        foreach (SessionPolicyRecord record in _ordered)
        {
            Want want = WantOf(record, now);
            record.Desired = want.Target;
            PolicyReason shown = want.Reason;
            MemoryTarget? effective = record.Effective;
            PolicyCommand? command = null;

            if (want.Target == MemoryTarget.Normal)
            {
                if (effective != MemoryTarget.Normal && !want.NoCommand && record.Browser is not null && record.EnvironmentId is not null)
                {
                    if (record.RestoreUnresolved && record.RestoreAttempts > _p.RestoreRetryDelays.Length)
                        shown = PolicyReason.RestoreUnresolved;
                    else if (record.RestoreUnresolved && record.NextRestoreAt > now)
                        shown = PolicyReason.RestoreRetryWait;
                    else if (want.Safety || record.RestoreUnresolved)
                        command = Emit(record, MemoryTarget.Normal, want.Reason, safety: true, now);
                    else if (!ordinaryEmitted && !(_lastOrdinaryRestoreAt is TimeSpan last && now - last < _p.OrdinaryRestoreStagger))
                    {
                        command = Emit(record, MemoryTarget.Normal, want.Reason, safety: false, now);
                        if (command is not null) { ordinaryEmitted = true; _lastOrdinaryRestoreAt = now; }
                    }
                    else shown = PolicyReason.StaggerWait;
                }
            }
            else if (effective != MemoryTarget.Low)
            {
                if (record.LastLowAt is TimeSpan lastLow && now - lastLow < _p.SessionLowCooldown) shown = PolicyReason.CooldownActive;
                else if (lowEmitted || _lastLowAt is TimeSpan globalLow && now - globalLow < _p.LowStagger) shown = PolicyReason.StaggerWait;
                else
                {
                    command = Emit(record, MemoryTarget.Low, want.Reason, safety: false, now);
                    if (command is not null) { lowEmitted = true; _lastLowAt = now; record.LastLowAt = now; }
                }
            }

            record.Reason = shown;
            if (command is not null) (commands ??= ImmutableArray.CreateBuilder<PolicyCommand>()).Add(command);
            else if (record.Desired != record.LoggedDesired || shown != record.LoggedReason) Log(now, record.Ordinal, shown);
            record.LoggedDesired = record.Desired;
            record.LoggedReason = shown;
        }
    }

    private PolicyCommand? Emit(SessionPolicyRecord record, MemoryTarget target, PolicyReason reason, bool safety, TimeSpan now)
    {
        var command = new PolicyCommand(++_nextCommandId, _epoch, record.Ordinal, record.ProfileId, record.SessionId,
            record.EnvironmentId!.Value, record.Browser!.Value, target, reason, safety, now);
        string? violation = Validate(command, now);
        if (violation is not null)
        {
            _violations++;
            Log(now, record.Ordinal, PolicyReason.InvariantViolation, target, failureType: violation);
            EngageLockout(now);
            return null;
        }
        record.Pending = command;
        if (target == MemoryTarget.Low) _lowCommands++;
        else
        {
            _normalCommands++;
            if (safety) _safetyRestores++;
        }
        Log(now, record.Ordinal, reason, target);
        return command;
    }

    /// <summary>
    /// Independent safety validation of a command against the current state. Returns the violated rule, or null.
    /// Deliberately re-derives every Low precondition instead of trusting the decision step.
    /// </summary>
    internal string? Validate(PolicyCommand command, TimeSpan now)
    {
        if (_shutdown) return "shutdown";
        if (!_byProfile.TryGetValue(command.ProfileId, out SessionPolicyRecord? record)) return "unknown-session";
        if (record.SessionId != command.SessionId || record.EnvironmentId != command.EnvironmentId || record.Browser != command.Browser)
            return "identity";
        if (record.State != SessionState.Running) return "not-running";
        if (command.Target == MemoryTarget.Normal) return null;   // Normal is always the safe direction
        if (command.ModeEpoch != _epoch) return "epoch";
        if (_mode == PolicyMode.Performance || _disabled || _lockedOut || _apiUnsupported) return "mode";
        if (record.Presence != SessionPresence.Background || record.PoppedOut) return "visible";
        if (record.Suspended || record.LowDisabled || record.RestoreUnresolved) return "session-blocked";
        if (!IdentityCurrent(record, now)) return "identity-unverified";
        if (record.BackgroundSince is not TimeSpan since || now - since < DwellFor(_mode)) return "dwell";
        if (_mode == PolicyMode.Balanced &&
            !(_pressure.EpisodeActive && _pressure.Level == PhysicalPressureLevel.Elevated) &&
            !(_budget.EpisodeActive && _budget.HasSustainedElevation(now))) return "pressure";
        return null;
    }

    internal bool IsCurrentLowCommand(PolicyCommand command) =>
        _byProfile.TryGetValue(command.ProfileId, out SessionPolicyRecord? record) &&
        record.Pending?.CommandId == command.CommandId && Validate(command, _now) is null;

    // ------------------------------------------------------------------ acknowledgements and failures

    private void Resolve(SessionPolicyRecord record, PolicyCommand command, PolicyOutcome outcome, string? failureType, TimeSpan now)
    {
        record.Pending = null;
        string? type = SanitizeType(failureType);
        Log(now, record.Ordinal, PolicyReason.CommandRecorded, command.Target, outcome, type);
        switch (outcome)
        {
            case PolicyOutcome.Simulated or PolicyOutcome.Applied:
                bool allowed = outcome == PolicyOutcome.Simulated ? Execution == PolicyExecution.Shadow : Execution == PolicyExecution.Adapter;
                if (outcome == PolicyOutcome.Simulated) _simulated++; else _applied++;
                record.Confirmed = command.Target;
                record.ConfirmedBy = outcome == PolicyOutcome.Simulated ? TargetConfirmation.Simulated : TargetConfirmation.Applied;
                if (command.Target == MemoryTarget.Normal)
                {
                    record.RestoreUnresolved = false;
                    record.RestoreAttempts = 0;
                    record.NextRestoreAt = null;
                }
                if (!allowed)
                {
                    // Shadow mode must never be told that a browser changed; an adapter never simulates.
                    _violations++;
                    Log(now, record.Ordinal, PolicyReason.InvariantViolation, command.Target, outcome, "execution");
                    EngageLockout(now);
                }
                break;
            case PolicyOutcome.Stale:
                _stale++;
                record.IdentityConfirmedAt = null;
                if (command.Target == MemoryTarget.Normal) MarkRestoreUnresolved(record, now);
                break;
            case PolicyOutcome.Unsupported:
                _unsupported++;
                if (!_apiUnsupported) { _apiUnsupported = true; _epoch++; Log(now, 0, PolicyReason.ApiUnsupported); }
                if (command.Target == MemoryTarget.Normal) MarkRestoreUnresolved(record, now);
                break;
            case PolicyOutcome.Suspended:
                _suspended++;
                // Nothing was written. A refused Low leaves the session alone; a refused Normal stays unresolved.
                if (command.Target == MemoryTarget.Normal) MarkRestoreUnresolved(record, now);
                else record.Suspended = true;
                break;
            default:
                _failed++;
                RegisterFailure(now);
                if (command.Target == MemoryTarget.Low)
                {
                    // Nothing else is ever attempted: no reload, suspension or termination. Only a back-off.
                    record.LowFailures++;
                    if (record.LowFailures > _p.LowFailureBackoff.Length)
                    {
                        record.LowDisabled = true;
                        Log(now, record.Ordinal, PolicyReason.SessionFailureLimit);
                    }
                    else record.LowBlockedUntil = now + _p.LowFailureBackoff[record.LowFailures - 1];
                }
                else MarkRestoreUnresolved(record, now);
                break;
        }
    }

    private void MarkRestoreUnresolved(SessionPolicyRecord record, TimeSpan now)
    {
        // Never reported as restored: the actual level is unknown until a later restoration is acknowledged.
        record.Confirmed = null;
        record.ConfirmedBy = TargetConfirmation.Unresolved;
        record.RestoreUnresolved = true;
        record.RestoreAttempts++;
        record.NextRestoreAt = record.RestoreAttempts <= _p.RestoreRetryDelays.Length
            ? now + _p.RestoreRetryDelays[record.RestoreAttempts - 1] : null;
        Log(now, record.Ordinal, PolicyReason.RestoreUnresolved);
    }

    private void MarkTargetUnknown(SessionPolicyRecord record)
    {
        record.Confirmed = null;
        record.ConfirmedBy = TargetConfirmation.Unresolved;
        record.RestoreUnresolved = true;
        record.RestoreAttempts = 0;
        record.NextRestoreAt = null;
    }

    private void RegisterFailure(TimeSpan now)
    {
        _recentFailures.Enqueue(now);
        while (_recentFailures.Count > 0 && now - _recentFailures.Peek() > _p.LockoutWindow) _recentFailures.Dequeue();
        while (_recentFailures.Count > _p.LockoutFailures) _recentFailures.Dequeue();
        if (_recentFailures.Count >= _p.LockoutFailures) EngageLockout(now);
    }

    private void EngageLockout(TimeSpan now)
    {
        if (_lockedOut) return;
        _lockedOut = true;
        _epoch++;
        Log(now, 0, PolicyReason.LockoutEngaged);
    }

    private void ShutDown(TimeSpan now)
    {
        // Processes are about to exit: nothing further is emitted, restored or acknowledged.
        foreach (SessionPolicyRecord record in _ordered) record.Pending = null;
        _shutdown = true;
        Log(now, 0, PolicyReason.Shutdown);
    }

    private static string? SanitizeType(string? type)
    {
        if (string.IsNullOrEmpty(type)) return null;
        // Type names only: never a message, path or URL.
        var clean = new string(type.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_').Take(64).ToArray());
        return clean.Length == 0 ? null : clean;
    }

    // ------------------------------------------------------------------ history and views

    private void Log(TimeSpan now, int ordinal, PolicyReason reason, MemoryTarget? command = null, PolicyOutcome? outcome = null,
        string? failureType = null)
    {
        var record = new PolicyDecisionRecord(++_sequence, now, _mode, _epoch, ordinal, reason, command, outcome, failureType);
        if (_historyCount < _history.Length)
        {
            _history[(_historyStart + _historyCount) % _history.Length] = record;
            _historyCount++;
        }
        else
        {
            _history[_historyStart] = record;
            _historyStart = (_historyStart + 1) % _history.Length;
            _dropped++;
        }
    }

    public PolicyEngineView View()
    {
        TimeSpan now = _now;
        var sessions = ImmutableArray.CreateBuilder<SessionPolicyView>(_ordered.Count);
        foreach (SessionPolicyRecord record in _ordered)
        {
            TimeSpan? cooldown = record.LastLowAt is TimeSpan lastLow && now - lastLow < _p.SessionLowCooldown
                ? _p.SessionLowCooldown - (now - lastLow) : null;
            sessions.Add(new SessionPolicyView(record.Ordinal, record.ProfileId, record.SessionId, record.State, record.Presence,
                record.PoppedOut, record.BackgroundSince is TimeSpan since ? now - since : null, record.Desired, record.Effective,
                record.Confirmed, record.ConfirmedBy, record.Pending, record.Reason, record.Identity, record.Eligible,
                record.LowFailures, record.LowDisabled, record.RestoreUnresolved, cooldown));
        }
        return new PolicyEngineView(Execution, _mode, _epoch, _disabled, _lockedOut, _apiUnsupported, _shutdown, _minimized, now,
            _pressure.View(now), sessions.MoveToImmutable(),
            new PolicyCounters(_evaluations, _lowCommands, _normalCommands, _safetyRestores, _simulated, _applied, _stale, _failed,
                _unsupported, _suspended, _timeouts, _ignoredAcks, _duplicates, _outOfOrder, _clockRegressions, _violations, _dropped))
        { BudgetEpisodeActive = _budget.EpisodeActive };
    }
}
