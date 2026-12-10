namespace PokeQuad.Sessions;

public enum SessionState
{
    Starting,
    Running,
    /// <summary>The browser process exited unexpectedly; the owner still holds the profile until it is closed or repaired.</summary>
    Faulted,
    Stopping,
    Stopped,
    Failed
}

/// <summary>Whether a running session is shown in a layout slot. Background sessions still run and count toward the limit.</summary>
public enum SessionPresence
{
    Background,
    Visible
}

/// <summary>A saved profile's status as the session layer sees it. Only the active states hold capacity.</summary>
public enum ProfileSessionStatus
{
    /// <summary>Saved only: no browser resources.</summary>
    NotRunning,
    Starting,
    Running,
    Faulted,
    Stopping,
    /// <summary>The user stopped it on purpose to resume later. No browser resources, no capacity.</summary>
    Sleeping,
    /// <summary>The last start failed. No browser resources, no capacity; Retry is available.</summary>
    Failed
}

public enum SessionStartDecision
{
    Started,
    UnknownProfile,
    ProfileNotEntitled,
    AlreadyActive,
    LimitReached,
    ShuttingDown
}

public sealed record SessionCounts(
    int SavedProfiles,
    int MaxSessions,
    int Active,
    int Starting,
    int Running,
    int Faulted,
    int Stopping,
    int Visible,
    int Background,
    int Sleeping,
    int Failed,
    int OverLimit);

/// <summary>
/// The single authority for which saved profiles have a running browser session.
/// Rules:
/// - at most <see cref="MaxSessions"/> active sessions (Starting, Running, Faulted, Stopping), background ones
///   included; capacity is reserved synchronously before any asynchronous start work;
/// - at most one active session per profile and per browser storage;
/// - a session holds its profile from Starting until it is Stopped or Failed;
/// - ending a session never deletes or changes the profile;
/// - lowering the capacity never stops a session: it blocks new starts, and the sessions above the new limit
///   are reported deterministically (latest started first) in <see cref="OverLimitSessions"/>.
/// All members are UI-thread affine.
/// </summary>
public sealed class SessionManager
{
    private readonly ProfileRegistry _profiles;
    private readonly IUiThreadAccess _ui;
    private readonly Dictionary<string, SessionHandle> _activeByProfile = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sleeping = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _lastFailure = new(StringComparer.Ordinal);
    private long _nextStartSequence;
    private bool _shuttingDown;

    public SessionManager(ProfileRegistry profiles, int maxSessions, IUiThreadAccess ui)
        : this(profiles, SessionCapacity.FromEntitlement(maxSessions), ui)
    {
    }

    public SessionManager(ProfileRegistry profiles, SessionCapacity capacity, IUiThreadAccess ui)
    {
        _profiles = profiles;
        _ui = ui;
        Capacity = capacity ?? throw new ArgumentNullException(nameof(capacity));
    }

    public SessionCapacity Capacity { get; private set; }
    public int MaxSessions => Capacity.MaxSessions;
    public bool IsShuttingDown => _shuttingDown;
    public ProfileRegistry Profiles => _profiles;

    public int ActiveCount
    {
        get { _ui.VerifyAccess(); return _activeByProfile.Count; }
    }

    public IReadOnlyList<SessionHandle> ActiveSessions
    {
        get { _ui.VerifyAccess(); return _activeByProfile.Values.OrderBy(handle => handle.StartSequence).ToArray(); }
    }

    public event EventHandler<SessionHandle>? SessionStateChanged;

    public bool IsActive(string profileId)
    {
        _ui.VerifyAccess();
        return _activeByProfile.ContainsKey(profileId);
    }

    public SessionHandle? Find(string profileId)
    {
        _ui.VerifyAccess();
        return _activeByProfile.GetValueOrDefault(profileId);
    }

    /// <summary>
    /// Entitlement changes apply to new starts only. Sessions already running above a lowered limit keep
    /// running (DRIFTR 1.x behaviour); <see cref="OverLimitSessions"/> lists them for the window to explain.
    /// </summary>
    public void UpdateMaxSessions(int maxSessions) => UpdateCapacity(SessionCapacity.FromEntitlement(maxSessions));

    public void UpdateCapacity(SessionCapacity capacity)
    {
        _ui.VerifyAccess();
        Capacity = capacity ?? throw new ArgumentNullException(nameof(capacity));
    }

    /// <summary>Active sessions beyond the current limit, latest started first. Never stopped automatically.</summary>
    public IReadOnlyList<SessionHandle> OverLimitSessions
    {
        get
        {
            _ui.VerifyAccess();
            return _activeByProfile.Values.OrderBy(handle => handle.StartSequence).Skip(MaxSessions)
                .Reverse().ToArray();
        }
    }

    public SessionStartDecision CanStart(string profileId)
    {
        _ui.VerifyAccess();
        if (_shuttingDown) return SessionStartDecision.ShuttingDown;
        SavedProfile? profile = _profiles.Find(profileId);
        if (profile is null) return SessionStartDecision.UnknownProfile;
        if (profile.LegacySlot is int slot && !Capacity.AllowsLegacySlot(slot))
            return SessionStartDecision.ProfileNotEntitled;
        if (_activeByProfile.ContainsKey(profileId) ||
            _activeByProfile.Values.Any(active => active.Profile.Storage.StorageIdentity == profile.Storage.StorageIdentity))
            return SessionStartDecision.AlreadyActive;
        if (_activeByProfile.Count >= MaxSessions) return SessionStartDecision.LimitReached;
        return SessionStartDecision.Started;
    }

    /// <summary>Reserves capacity and the profile synchronously. Everything asynchronous happens after this.</summary>
    public SessionStartDecision TryBeginStart(string profileId, out SessionHandle? handle)
    {
        SessionStartDecision decision = CanStart(profileId);
        handle = null;
        if (decision != SessionStartDecision.Started) return decision;
        handle = new SessionHandle(this, _profiles.Get(profileId), ++_nextStartSequence);
        _activeByProfile.Add(profileId, handle);
        _sleeping.Remove(profileId);
        Raise(handle);
        return decision;
    }

    /// <summary>Refuses new sessions from now on. Existing sessions are stopped by their owners.</summary>
    public void BeginShutdown()
    {
        _ui.VerifyAccess();
        _shuttingDown = true;
    }

    public ProfileSessionStatus GetStatus(string profileId)
    {
        _ui.VerifyAccess();
        if (_activeByProfile.TryGetValue(profileId, out SessionHandle? handle))
        {
            return handle.State switch
            {
                SessionState.Starting => ProfileSessionStatus.Starting,
                SessionState.Running => ProfileSessionStatus.Running,
                SessionState.Faulted => ProfileSessionStatus.Faulted,
                _ => ProfileSessionStatus.Stopping
            };
        }
        if (_sleeping.Contains(profileId)) return ProfileSessionStatus.Sleeping;
        if (_lastFailure.ContainsKey(profileId)) return ProfileSessionStatus.Failed;
        return ProfileSessionStatus.NotRunning;
    }

    public string? LastFailure(string profileId)
    {
        _ui.VerifyAccess();
        return _lastFailure.GetValueOrDefault(profileId);
    }

    /// <summary>Records that a stopped profile was put to sleep by the user. It holds no capacity or resources.</summary>
    public void MarkSleeping(string profileId)
    {
        _ui.VerifyAccess();
        if (_profiles.Find(profileId) is null) throw new KeyNotFoundException($"Profile '{profileId}' is not registered.");
        if (_activeByProfile.ContainsKey(profileId))
            throw new InvalidOperationException($"Profile '{profileId}' is still running; stop it before it can sleep.");
        _sleeping.Add(profileId);
        _lastFailure.Remove(profileId);
    }

    public void ClearSleeping(string profileId)
    {
        _ui.VerifyAccess();
        _sleeping.Remove(profileId);
    }

    public SessionCounts Counts()
    {
        _ui.VerifyAccess();
        SessionHandle[] active = _activeByProfile.Values.ToArray();
        static bool Running(SessionHandle handle) => handle.State is SessionState.Running or SessionState.Faulted;
        return new SessionCounts(
            SavedProfiles: _profiles.Profiles.Count,
            MaxSessions: MaxSessions,
            Active: active.Length,
            Starting: active.Count(handle => handle.State == SessionState.Starting),
            Running: active.Count(handle => handle.State == SessionState.Running),
            Faulted: active.Count(handle => handle.State == SessionState.Faulted),
            Stopping: active.Count(handle => handle.State == SessionState.Stopping),
            Visible: active.Count(handle => Running(handle) && handle.Presence == SessionPresence.Visible),
            Background: active.Count(handle => Running(handle) && handle.Presence == SessionPresence.Background),
            Sleeping: _sleeping.Count,
            Failed: _lastFailure.Keys.Count(id => !_activeByProfile.ContainsKey(id) && !_sleeping.Contains(id)),
            OverLimit: Math.Max(0, active.Length - MaxSessions));
    }

    internal void Transition(SessionHandle handle, SessionState next)
    {
        _ui.VerifyAccess();
        if (!IsAllowed(handle.State, next))
            throw new InvalidOperationException($"Session for '{handle.Profile.Id}' cannot move from {handle.State} to {next}.");
        handle.SetState(next);
        if (next == SessionState.Running) _lastFailure.Remove(handle.Profile.Id);
        if (next == SessionState.Failed) _lastFailure[handle.Profile.Id] = handle.FailureReason ?? "unknown";
        if (next is SessionState.Stopped or SessionState.Failed &&
            _activeByProfile.TryGetValue(handle.Profile.Id, out SessionHandle? current) && ReferenceEquals(current, handle))
        {
            _activeByProfile.Remove(handle.Profile.Id);
        }
        Raise(handle);
    }

    internal void PresenceChanged(SessionHandle handle)
    {
        _ui.VerifyAccess();
        Raise(handle);
    }

    internal void VerifyAccess() => _ui.VerifyAccess();

    private static bool IsAllowed(SessionState from, SessionState to) => (from, to) switch
    {
        (SessionState.Starting, SessionState.Running or SessionState.Failed or SessionState.Stopping or SessionState.Stopped) => true,
        (SessionState.Running, SessionState.Faulted or SessionState.Stopping or SessionState.Stopped) => true,
        (SessionState.Faulted, SessionState.Running or SessionState.Stopping or SessionState.Stopped) => true,
        (SessionState.Stopping, SessionState.Stopped) => true,
        _ => false
    };

    private void Raise(SessionHandle handle) => SessionStateChanged?.Invoke(this, handle);
}

/// <summary>One browser session's claim on a saved profile.</summary>
public sealed class SessionHandle
{
    private readonly SessionManager _manager;

    internal SessionHandle(SessionManager manager, SavedProfile profile, long startSequence)
    {
        _manager = manager;
        Profile = profile;
        StartSequence = startSequence;
    }

    public Guid Id { get; } = Guid.NewGuid();
    public SavedProfile Profile { get; }
    /// <summary>Monotonic start order within one manager; used for deterministic over-limit reporting.</summary>
    public long StartSequence { get; }
    public SessionState State { get; private set; } = SessionState.Starting;
    public SessionPresence Presence { get; private set; } = SessionPresence.Background;
    public string? FailureReason { get; private set; }
    public bool IsReleased => State is SessionState.Stopped or SessionState.Failed;

    internal void SetState(SessionState state) => State = state;

    /// <summary>Shown in a layout slot or running in the background. Never starts or stops anything.</summary>
    public void SetPresence(SessionPresence presence)
    {
        _manager.VerifyAccess();
        if (IsReleased || Presence == presence) return;
        Presence = presence;
        _manager.PresenceChanged(this);
    }

    public void MarkRunning() => _manager.Transition(this, SessionState.Running);

    public void MarkFaulted()
    {
        if (State == SessionState.Running) _manager.Transition(this, SessionState.Faulted);
    }

    public void MarkRecovered()
    {
        if (State == SessionState.Faulted) _manager.Transition(this, SessionState.Running);
    }

    /// <summary>Releases the profile after a start that did not complete. Idempotent once released.</summary>
    public void MarkFailed(string reason)
    {
        if (IsReleased) return;
        FailureReason = reason;
        _manager.Transition(this, State == SessionState.Starting ? SessionState.Failed : SessionState.Stopped);
    }

    /// <summary>The owner has started tearing the browser down; the profile stays held until <see cref="MarkStopped"/>.</summary>
    public void BeginStop()
    {
        if (State is SessionState.Starting or SessionState.Running or SessionState.Faulted)
            _manager.Transition(this, SessionState.Stopping);
    }

    /// <summary>Releases the profile. Idempotent.</summary>
    public void MarkStopped()
    {
        if (!IsReleased) _manager.Transition(this, SessionState.Stopped);
    }
}
