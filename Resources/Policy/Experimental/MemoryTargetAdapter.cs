using System.Collections.Immutable;
using System.Diagnostics;
using PokeQuad.Sessions;

namespace PokeQuad.Resources.Policy.Experimental;

// DRIFTR 2.1: the WebView2 memory-target adapter behind Balanced and Conservative. The main window arms it for every
// plan, but it can write Low only while its authorization allows it (the user's explicit opt-in in the public build) and
// only for a browser whose profile lies in DRIFTR's own profile tree. Every write is re-verified against the live
// browser at the moment it happens, confirmed by read-back, and limited to Normal or Low: nothing here suspends,
// reloads, navigates, trims, clears or closes a browser.

/// <summary>Who may receive a Low target. Normal (the safe direction) never depends on <see cref="AllowsLow"/>.</summary>
public interface IMemoryTargetAuthorization
{
    bool AllowsLow { get; }
    bool Covers(string? profilePath, string? documentUrl);
}

/// <summary>The runtime lacks the memory-target interface (the SDK reports NotImplementedException).</summary>
public sealed class MemoryTargetUnsupportedException(Exception? inner = null)
    : Exception("The WebView2 Runtime does not support memory usage target levels.", inner);

/// <summary>
/// One session's live browser as the adapter sees it at write time. Every member reads the authoritative state now
/// (session manager, orchestrator lease, the window's pop-out map and the live CoreWebView2); nothing is cached.
/// </summary>
public interface IMemoryTargetBrowser
{
    Guid SessionId { get; }
    Guid? EnvironmentId { get; }
    SessionState State { get; }
    SessionPresence Presence { get; }
    bool PoppedOut { get; }
    /// <summary>True on the browser's own dispatcher thread (WebView2 requires its UI thread).</summary>
    bool OnOwningThread { get; }
    string? ProfilePath { get; }
    /// <summary>Used only for the synthetic-origin check; never stored or logged.</summary>
    string? DocumentUrl { get; }
    /// <summary>The live browser process (PID plus creation time), or null when there is none or it cannot be read.</summary>
    BrowserIdentity? LiveBrowser();
    bool IsSuspended { get; }
    /// <summary>Reads the target back. Throws <see cref="MemoryTargetUnsupportedException"/> when the API is missing.</summary>
    MemoryTarget Read();
    /// <summary>Requests a target. Only Normal and Low exist. Throws <see cref="MemoryTargetUnsupportedException"/> when the API is missing.</summary>
    void Write(MemoryTarget target);
}

public interface IMemoryTargetDirectory
{
    /// <summary>The live browser of the profile's active session, or null.</summary>
    IMemoryTargetBrowser? Find(string profileId);
}

/// <summary>Why the adapter wrote nothing, or what went wrong after a write. Stable codes (diagnostics contract).</summary>
public enum AdapterRefusal
{
    None,
    Disarmed,
    SessionNotFound,
    WrongThread,
    Generation,
    NotRunning,
    OutsideSyntheticFixture,
    BrowserInstance,
    Epoch,
    Visible,
    Suspended,
    Unsupported,
    SetterFailed,
    ReadbackFailed,
    ReadbackMismatch
}

/// <summary>One executed command: requested target, verified outcome, and how long the write and readback took.</summary>
public sealed record AdapterRecord(
    long Sequence, long CommandId, int SessionOrdinal, Guid SessionId, MemoryTarget Requested, PolicyReason Reason, bool Safety,
    PolicyOutcome Outcome, AdapterRefusal Refusal, MemoryTarget? ReadBack, double ExecuteMicroseconds, TimeSpan At);

/// <summary>
/// The memory-target action executor. For every command, on the browser's dispatcher, it resolves the live session,
/// re-verifies generation, lifecycle, ownership (profile tree), browser instance, (for Low) the mode epoch and authoritative
/// visibility, writes the target, reads it back, and acknowledges <see cref="PolicyOutcome.Applied"/> only when the
/// read-back equals the request. It never retries, reloads, suspends, trims, terminates or clears anything: retries,
/// back-off and lockout belong to the policy engine.
/// </summary>
public sealed class MemoryTargetAdapter : IPolicyCommandSink
{
    public const int RecordCapacity = 128;
    private readonly IMemoryTargetAuthorization _authorization;
    private readonly IMemoryTargetDirectory _directory;
    private readonly Func<long> _currentEpoch;
    private readonly Func<TimeSpan> _clock;
    private readonly Func<PolicyCommand, bool>? _isCurrentLow;
    private readonly AdapterRecord[] _records = new AdapterRecord[RecordCapacity];
    private readonly Dictionary<string, MemoryTarget> _lastReadBack = new(StringComparer.Ordinal);
    private int _recordStart, _recordCount;
    private long _sequence;

    internal MemoryTargetAdapter(IMemoryTargetAuthorization authorization, IMemoryTargetDirectory directory, Func<long> currentEpoch,
        Func<TimeSpan> clock, Func<PolicyCommand, bool>? isCurrentLow = null)
    {
        _authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _currentEpoch = currentEpoch ?? throw new ArgumentNullException(nameof(currentEpoch));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _isCurrentLow = isCurrentLow;
    }

    public PolicyExecution Execution => PolicyExecution.Adapter;
    /// <summary>False after the emergency disable: every Low is refused; Normal stays allowed (the safe direction).</summary>
    public bool Armed { get; private set; } = true;
    internal bool AuthorizationAvailable => _authorization.AllowsLow;
    public long Writes { get; private set; }
    public long LowApplied { get; private set; }
    public long NormalApplied { get; private set; }
    public long Refused { get; private set; }
    public long Failures { get; private set; }

    /// <summary>Emergency disable: refuse every further Low. Irreversible for this adapter instance.</summary>
    public void Disarm() => Armed = false;

    /// <summary>The bounded execution record, oldest first (ordinals and codes only).</summary>
    public IReadOnlyList<AdapterRecord> Records
    {
        get
        {
            var items = new AdapterRecord[_recordCount];
            for (int index = 0; index < _recordCount; index++) items[index] = _records[(_recordStart + index) % RecordCapacity];
            return items;
        }
    }

    /// <summary>The last target read back from a profile's browser by this adapter, if any.</summary>
    public MemoryTarget? LastReadBack(string profileId) => _lastReadBack.TryGetValue(profileId, out MemoryTarget target) ? target : null;

    public PolicyAck? Execute(PolicyCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        long started = Stopwatch.GetTimestamp();
        (PolicyOutcome outcome, AdapterRefusal refusal, MemoryTarget? readBack) = Apply(command, out bool targetUncertain);
        double micros = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
        if (outcome == PolicyOutcome.Applied)
        {
            if (command.Target == MemoryTarget.Low) LowApplied++; else NormalApplied++;
        }
        else if (outcome == PolicyOutcome.Failed) Failures++;
        else Refused++;
        if (readBack is MemoryTarget value) _lastReadBack[command.ProfileId] = value;
        Record(new AdapterRecord(++_sequence, command.CommandId, command.SessionOrdinal, command.SessionId, command.Target,
            command.Reason, command.Safety, outcome, refusal, readBack, Math.Round(micros, 1), _clock()));
        return new PolicyAck(command.CommandId, outcome, refusal == AdapterRefusal.None ? null : refusal.ToString(), targetUncertain);
    }

    private (PolicyOutcome, AdapterRefusal, MemoryTarget?) Apply(PolicyCommand command, out bool targetUncertain)
    {
        targetUncertain = false;
        if (command.Target is not (MemoryTarget.Normal or MemoryTarget.Low)) return (PolicyOutcome.Failed, AdapterRefusal.SetterFailed, null);
        bool low = command.Target == MemoryTarget.Low;
        if (low && (!Armed || !_authorization.AllowsLow)) return (PolicyOutcome.Stale, AdapterRefusal.Disarmed, null);
        IMemoryTargetBrowser? browser = _directory.Find(command.ProfileId);
        if (browser is null) return (PolicyOutcome.Stale, AdapterRefusal.SessionNotFound, null);
        // Nothing below may run off the browser's dispatcher: WebView2 objects are thread-affine.
        if (!browser.OnOwningThread) return (PolicyOutcome.Failed, AdapterRefusal.WrongThread, null);
        if (browser.SessionId != command.SessionId || browser.EnvironmentId != command.EnvironmentId)
            return (PolicyOutcome.Stale, AdapterRefusal.Generation, null);
        if (browser.State != SessionState.Running) return (PolicyOutcome.Stale, AdapterRefusal.NotRunning, null);
        if (!_authorization.Covers(browser.ProfilePath, browser.DocumentUrl))
            return (PolicyOutcome.Stale, AdapterRefusal.OutsideSyntheticFixture, null);
        if (browser.LiveBrowser() is not BrowserIdentity live || live != command.Browser)
            return (PolicyOutcome.Stale, AdapterRefusal.BrowserInstance, null);
        if (low)
        {
            // Re-checked at write time, independently of the engine: an old epoch, or a session that is visible or
            // popped out now, never receives a Low, however recently it was decided.
            if (command.ModeEpoch != _currentEpoch() || _isCurrentLow?.Invoke(command) == false)
                return (PolicyOutcome.Stale, AdapterRefusal.Epoch, null);
            if (browser.Presence != SessionPresence.Background || browser.PoppedOut) return (PolicyOutcome.Stale, AdapterRefusal.Visible, null);
        }
        if (browser.IsSuspended) return (PolicyOutcome.Suspended, AdapterRefusal.Suspended, null);
        if (low && (!Armed || !_authorization.AllowsLow)) return (PolicyOutcome.Stale, AdapterRefusal.Disarmed, null);
        try
        {
            Writes++;
            browser.Write(command.Target);
        }
        catch (MemoryTargetUnsupportedException) { return (PolicyOutcome.Unsupported, AdapterRefusal.Unsupported, null); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            targetUncertain = true;
            return (PolicyOutcome.Failed, AdapterRefusal.SetterFailed, null);
        }
        targetUncertain = true;
        MemoryTarget readBack;
        try { readBack = browser.Read(); }
        catch (MemoryTargetUnsupportedException) { return (PolicyOutcome.Unsupported, AdapterRefusal.Unsupported, null); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (PolicyOutcome.Failed, AdapterRefusal.ReadbackFailed, null);
        }
        targetUncertain = false;
        // Applied means confirmed by readback, never merely "the setter returned".
        return readBack == command.Target
            ? (PolicyOutcome.Applied, AdapterRefusal.None, readBack)
            : (PolicyOutcome.Failed, AdapterRefusal.ReadbackMismatch, readBack);
    }

    private void Record(AdapterRecord record)
    {
        if (_recordCount < RecordCapacity) { _records[(_recordStart + _recordCount) % RecordCapacity] = record; _recordCount++; }
        else { _records[_recordStart] = record; _recordStart = (_recordStart + 1) % RecordCapacity; }
    }
}

/// <summary>A verification read of one live browser after an emergency disable (nothing is written by the audit).</summary>
public sealed record EmergencyAuditRow(int SessionOrdinal, MemoryTarget? Desired, MemoryTarget? Confirmed, MemoryTarget? ReadBack, bool Unresolved);

public sealed record EmergencyReport(int RestoresRequested, int RestoresConfirmed, ImmutableArray<EmergencyAuditRow> Audit)
{
    /// <summary>Browsers that still read Low, or could not be read, or whose restoration was not confirmed.</summary>
    public int Unresolved => Audit.Count(row => row.Unresolved);
}
