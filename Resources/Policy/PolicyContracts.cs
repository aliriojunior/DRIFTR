using System.Collections.Immutable;
using PokeQuad.Sessions;

namespace PokeQuad.Resources.Policy;

// DRIFTR 2.0 Phase 5E.1: contracts of the deterministic resource policy engine (shadow mode).
// Nothing in this namespace touches WebView2, WPF, a clock, a timer, a file or the network. The only consumer of
// commands in this phase is ShadowPolicySink, which records them as simulated and never changes a browser.

/// <summary>Policy modes. The configured mode is Performance until an owner-authorized phase (O5).</summary>
public enum PolicyMode { Performance, Balanced, Conservative }

/// <summary>The two WebView2 memory usage target levels the policy reasons about. Normal is the runtime default.</summary>
public enum MemoryTarget { Normal, Low }

/// <summary>
/// How the engine's confirmed target is known. <see cref="Simulated"/> is the only confirmation shadow mode can produce;
/// <see cref="Applied"/> is reserved for a future, separately authorized adapter and is refused in shadow mode.
/// </summary>
public enum TargetConfirmation
{
    /// <summary>Never written: the browser is at WebView2's default level (Normal).</summary>
    RuntimeDefault,
    Simulated,
    Applied,
    /// <summary>A Normal restoration failed or timed out: the actual level is not known and is reported as unresolved.</summary>
    Unresolved
}

/// <summary>Who executes commands. Shadow is the only execution the product constructs in Phase 5E.1.</summary>
public enum PolicyExecution { Shadow, Adapter }

/// <summary>Result of one command, reported back by the sink or a future adapter.</summary>
public enum PolicyOutcome
{
    /// <summary>Shadow mode: recorded, nothing was written.</summary>
    Simulated,
    /// <summary>A future adapter wrote the level to the verified browser. Refused while the engine runs in shadow mode.</summary>
    Applied,
    /// <summary>The command's identity no longer matches the live browser (or its epoch is old for a Low); nothing was written.</summary>
    Stale,
    /// <summary>The runtime lacks the memory-target API. Nothing was written; optimization stays unavailable for the run.</summary>
    Unsupported,
    /// <summary>The view is suspended (not by DRIFTR); nothing was written.</summary>
    Suspended,
    /// <summary>The write failed. Never escalates to another kind of action.</summary>
    Failed
}

/// <summary>Physical-memory pressure as Balanced sees it. Commit pressure is reported separately (O3).</summary>
public enum PhysicalPressureLevel
{
    /// <summary>No fresh, trustworthy physical reading: never treated as Normal and never a trigger.</summary>
    Unknown,
    /// <summary>Confirmed normal: RAM load below the recovery threshold and no low-memory notification.</summary>
    Normal,
    /// <summary>Between the recovery and the pressure thresholds (hysteresis band): counts toward neither.</summary>
    Band,
    /// <summary>RAM load at or above the pressure threshold, or Windows' low-memory notification.</summary>
    Elevated
}

public enum IdentityStatus
{
    /// <summary>No current snapshot has confirmed this generation's browser instance yet.</summary>
    Unverified,
    /// <summary>A current snapshot confirmed the browser instance (PID + creation time) of this exact generation.</summary>
    Verified
}

/// <summary>
/// Stable reason codes. The numeric values are part of the diagnostics contract and never change meaning; the text is
/// localized in UiText ("policy.reason.&lt;Name&gt;").
/// </summary>
public enum PolicyReason
{
    None = 0,
    // Why Low is proposed.
    BackgroundDwellElapsed = 10,
    SustainedPhysicalPressure = 11,
    SustainedBudgetExceedance = 12,
    // Safety restorations: immediate, never staggered and never delayed by an optimization cooldown.
    SessionVisible = 20,
    PoppedOut = 21,
    ModePerformance = 22,
    OptimizationDisabled = 23,
    FailureLockout = 24,
    // Ordinary restorations: staggered.
    PressureRecovered = 30,
    UnknownPressureGraceExpired = 31,
    ModeRuleNoLongerHolds = 32,
    BudgetRecovered = 33,
    BudgetMeasurementExpired = 34,
    // Why nothing is proposed.
    DwellPending = 40,
    PressureNotSustained = 41,
    PressureUnknown = 42,
    CommitOnlyPressure = 43,
    IdentityUnverified = 44,
    CooldownActive = 45,
    StaggerWait = 46,
    FailureBackoff = 47,
    SessionFailureLimit = 48,
    ApiUnsupported = 49,
    Suspended = 50,
    NotRunning = 51,
    RestoreRetryWait = 52,
    // Lifecycle and engine events.
    SessionStarted = 60,
    SessionEnded = 61,
    GenerationReplaced = 62,
    BrowserLost = 63,
    BrowserReplaced = 64,
    ModeChanged = 65,
    PressureEpisodeStarted = 66,
    PressureEpisodeEnded = 67,
    LockoutEngaged = 68,
    LockoutCleared = 69,
    Shutdown = 70,
    ClockRegression = 71,
    ClockDiscontinuity = 72,
    OutOfOrderSample = 73,
    // Outcomes.
    AcknowledgementIgnored = 80,
    RestoreUnresolved = 81,
    AcknowledgementTimeout = 82,
    InvariantViolation = 83,
    CommandRecorded = 84
}

public enum PolicyEventKind { Lifecycle, Sample, Tick, Configuration, Shutdown }

/// <summary>A browser process instance: PID plus creation time (FILETIME ticks), so a reused PID never matches.</summary>
public readonly record struct BrowserIdentity(int ProcessId, long CreationFileTime);

/// <summary>
/// One session as the authoritative session layer reports it now (never from a snapshot). <see cref="PoppedOut"/> is
/// protected as visible even when the pop-out window is minimized (O8).
/// </summary>
public sealed record PolicySessionFact(
    string ProfileId, Guid SessionId, Guid? EnvironmentId, SessionState State, SessionPresence Presence, bool PoppedOut);

/// <summary>What one resource snapshot says about a session generation: used only to verify the browser identity.</summary>
public sealed record ObservedSession(Guid SessionId, Guid? EnvironmentId, BrowserIdentity? Browser);

/// <summary>
/// Facts from one resource snapshot. Derived from the existing monitor's snapshot; the policy has no sampler of its own.
/// The complementary process census is deliberately absent: it never gates or targets a decision.
/// </summary>
public sealed record PolicySample(
    DateTimeOffset MeasuredAt, PhysicalPressureLevel Physical, bool CommitPressure,
    IReadOnlyDictionary<string, ObservedSession> Sessions, long? ApplicationRamBytes = null, int? RunningSessions = null);

/// <summary>
/// One evaluation's input. <see cref="Now"/> comes from an injected monotonic clock; wall-clock time is only used to
/// order snapshots. <see cref="Sessions"/> is the complete authoritative set of active sessions.
/// </summary>
public sealed record PolicyInput(
    TimeSpan Now, PolicyEventKind Event, PolicyMode Mode, bool OptimizationDisabled, bool ApplicationMinimized,
    IReadOnlyList<PolicySessionFact> Sessions, PolicySample? Sample = null, long? BudgetBytes = null);

/// <summary>
/// A proposed memory-target change. It carries the full identity of the intended generation and browser instance, so
/// a future adapter can refuse it when the live browser differs (see Resource-Policy-Shadow-Mode-v2.md, adapter contract).
/// </summary>
public sealed record PolicyCommand(
    long CommandId, long ModeEpoch, int SessionOrdinal, string ProfileId, Guid SessionId, Guid EnvironmentId,
    BrowserIdentity Browser, MemoryTarget Target, PolicyReason Reason, bool Safety, TimeSpan IssuedAt);

public sealed record PolicyAck(long CommandId, PolicyOutcome Outcome, string? FailureType = null, bool TargetUncertain = false);

/// <summary>Receives commands. Phase 5E.1 has exactly one implementation in the product: <see cref="ShadowPolicySink"/>.</summary>
public interface IPolicyCommandSink
{
    PolicyExecution Execution { get; }
    /// <summary>Returns the acknowledgement synchronously, or null when it will arrive later.</summary>
    PolicyAck? Execute(PolicyCommand command);
}

/// <summary>Monotonic time. Must never go backwards; the engine still tolerates (and counts) a regression.</summary>
public interface IPolicyClock
{
    TimeSpan Now { get; }
}

/// <summary>The authoritative session layer as the policy service reads it (dispatcher-affine).</summary>
public interface IPolicySessionSource
{
    IReadOnlyList<PolicySessionFact> Current();
    bool ApplicationMinimized { get; }
    /// <summary>Raised synchronously on every lifecycle or presence change.</summary>
    event EventHandler? Changed;
}

/// <summary>
/// Approved initial engineering configuration (owner decisions O2-O4). Centralized and not a user setting. Durations
/// are measured on the monotonic clock.
/// </summary>
public sealed record ResourcePolicyParameters
{
    public TimeSpan ConservativeBackgroundDwell { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan BalancedBackgroundDwell { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan PressureSustain { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan RecoveryHysteresis { get; init; } = TimeSpan.FromSeconds(300);
    public TimeSpan UnknownPressureGrace { get; init; } = TimeSpan.FromSeconds(600);
    /// <summary>A pressure reading or identity confirmation older than this is stale (three monitor intervals plus margin).</summary>
    public TimeSpan ObservationMaxAge { get; init; } = TimeSpan.FromSeconds(16);
    public int PhysicalPressurePercent { get; init; } = 80;
    public int PhysicalRecoveryPercent { get; init; } = 75;
    public const int BudgetRecoveryPercent = 90;
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromSeconds(2);
    public double CommitPressureFraction { get; init; } = 0.80;
    /// <summary>At most one Low per session in this period. Restorations are exempt.</summary>
    public TimeSpan SessionLowCooldown { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>At most one Low across all sessions in this period.</summary>
    public TimeSpan LowStagger { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>At most one ordinary (non-safety) restoration in this period. Safety restorations are never staggered.</summary>
    public TimeSpan OrdinaryRestoreStagger { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>Low back-off after the first and second failure of a generation; the third disables Low for it.</summary>
    public ImmutableArray<TimeSpan> LowFailureBackoff { get; init; } = [TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5)];
    /// <summary>Retry delays of a failed Normal restoration; after the last one it stays unresolved until a new trigger.</summary>
    public ImmutableArray<TimeSpan> RestoreRetryDelays { get; init; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120)];
    public int LockoutFailures { get; init; } = 3;
    public TimeSpan LockoutWindow { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan AcknowledgementTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Consecutive snapshots older than the last accepted one before a wall-clock step back is accepted.</summary>
    public int OutOfOrderTolerance { get; init; } = 3;
    public int HistoryCapacity { get; init; } = 256;

    public static ResourcePolicyParameters Default { get; } = new();

    public void Validate()
    {
        static void Positive(TimeSpan value, string name)
        {
            if (value <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(name);
        }
        Positive(ConservativeBackgroundDwell, nameof(ConservativeBackgroundDwell));
        Positive(BalancedBackgroundDwell, nameof(BalancedBackgroundDwell));
        Positive(PressureSustain, nameof(PressureSustain));
        Positive(RecoveryHysteresis, nameof(RecoveryHysteresis));
        Positive(UnknownPressureGrace, nameof(UnknownPressureGrace));
        Positive(ObservationMaxAge, nameof(ObservationMaxAge));
        Positive(SessionLowCooldown, nameof(SessionLowCooldown));
        Positive(LowStagger, nameof(LowStagger));
        Positive(OrdinaryRestoreStagger, nameof(OrdinaryRestoreStagger));
        Positive(LockoutWindow, nameof(LockoutWindow));
        Positive(AcknowledgementTimeout, nameof(AcknowledgementTimeout));
        if (PhysicalRecoveryPercent >= PhysicalPressurePercent || PhysicalRecoveryPercent <= 0 || PhysicalPressurePercent > 100)
            throw new ArgumentOutOfRangeException(nameof(PhysicalRecoveryPercent), "Recovery must be below the pressure threshold.");
        if (CommitPressureFraction is <= 0 or > 1) throw new ArgumentOutOfRangeException(nameof(CommitPressureFraction));
        if (LowFailureBackoff.IsDefault || RestoreRetryDelays.IsDefault || LowFailureBackoff.Any(d => d <= TimeSpan.Zero) ||
            RestoreRetryDelays.Any(d => d <= TimeSpan.Zero))
            throw new ArgumentOutOfRangeException(nameof(LowFailureBackoff));
        if (LockoutFailures < 1 || OutOfOrderTolerance < 1 || HistoryCapacity is < 16 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(HistoryCapacity));
    }
}

/// <summary>One bounded, privacy-safe history entry: ordinals and codes only (no account, profile, URL or path).</summary>
public sealed record PolicyDecisionRecord(
    long Sequence, TimeSpan At, PolicyMode Mode, long ModeEpoch, int SessionOrdinal, PolicyReason Reason,
    MemoryTarget? Command, PolicyOutcome? Outcome, string? FailureType);

public sealed record PressureView(
    PhysicalPressureLevel Level, bool Known, bool EpisodeActive, TimeSpan? ElevatedFor, TimeSpan? NormalFor,
    TimeSpan? UnknownFor, bool CommitWarning);

public sealed record SessionPolicyView(
    int Ordinal, string ProfileId, Guid SessionId, SessionState State, SessionPresence Presence, bool PoppedOut,
    TimeSpan? BackgroundFor, MemoryTarget Desired, MemoryTarget? Effective, MemoryTarget? Confirmed,
    TargetConfirmation ConfirmedBy, PolicyCommand? Pending, PolicyReason Reason, IdentityStatus Identity,
    bool Eligible, int Failures, bool LowDisabled, bool RestoreUnresolved, TimeSpan? CooldownRemaining);

public sealed record PolicyCounters(
    long Evaluations, long LowCommands, long NormalCommands, long SafetyRestores, long Simulated, long Applied,
    long Stale, long Failed, long Unsupported, long Suspended, long Timeouts, long IgnoredAcks, long DuplicateSamples,
    long OutOfOrderSamples, long ClockRegressions, long InvariantViolations, long HistoryDropped);

public sealed record PolicyEngineView(
    PolicyExecution Execution, PolicyMode Mode, long ModeEpoch, bool Disabled, bool LockedOut, bool ApiUnsupported,
    bool ShutDown, bool ApplicationMinimized, TimeSpan Now, PressureView Pressure,
    ImmutableArray<SessionPolicyView> Sessions, PolicyCounters Counters)
{
    public bool BudgetEpisodeActive { get; init; }
    public int Eligible => Sessions.Count(session => session.Eligible);
    public int ProposedLow => Sessions.Count(session => session.Desired == MemoryTarget.Low);
    public int EffectiveLow => Sessions.Count(session => session.Effective == MemoryTarget.Low);
}

public sealed record PolicyEvaluation(ImmutableArray<PolicyCommand> Commands)
{
    public static PolicyEvaluation Empty { get; } = new(ImmutableArray<PolicyCommand>.Empty);
}
