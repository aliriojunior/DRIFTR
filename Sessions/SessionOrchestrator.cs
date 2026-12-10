namespace PokeQuad.Sessions;

public enum BrowserHostEvent
{
    /// <summary>The environment's browser process exited unexpectedly; the session is Faulted.</summary>
    BrowserProcessExited,
    /// <summary>A page navigated successfully after a fault; the session is Running again.</summary>
    Recovered
}

/// <summary>One session's browser surface (for WebView2: one control and its controller). UI-thread affine.</summary>
public interface ISessionBrowserHost<TEnvironment> where TEnvironment : class
{
    /// <summary>Creates the browser on the leased environment, wires events and starts the first navigation.</summary>
    Task AttachAsync(EnvironmentLease<TEnvironment> lease);

    /// <summary>Undoes a partial attach. Must not throw.</summary>
    void CleanupAfterFailedAttach();

    void SetVisible(bool visible);

    /// <summary>Closes the browser surface (the controller). Never deletes profile data. Must not throw.</summary>
    void Close();

    event EventHandler<BrowserHostEvent>? HostEvent;
}

public interface ISessionBrowserHostFactory<TEnvironment> where TEnvironment : class
{
    ISessionBrowserHost<TEnvironment> Create(SavedProfile profile);
}

/// <summary>Completes when the environment's browser process has exited. Call it before closing the last controller.</summary>
public interface IBrowserExitObserver<TEnvironment> where TEnvironment : class
{
    Task WhenExitedAsync(TEnvironment environment);
}

public enum SessionOperationOutcome
{
    Done,
    /// <summary>Refused before any resource was touched (see <see cref="SessionOperationResult.Decision"/>).</summary>
    Rejected,
    /// <summary>The browser could not start; everything acquired was released and Retry is available.</summary>
    Failed,
    /// <summary>A stop or shutdown arrived during startup; everything acquired was released.</summary>
    Cancelled,
    NotActive,
    NoFreeSlot,
    NotApplicable
}

public sealed record SessionOperationResult(
    SessionOperationOutcome Outcome,
    SessionStartDecision? Decision = null,
    string? Detail = null,
    string? DisplacedProfileId = null,
    int? Slot = null)
{
    public bool Succeeded => Outcome == SessionOperationOutcome.Done;
}

public sealed record OrchestratorShutdownReport(int SessionsStopped, int ExitWaitsTimedOut);

/// <summary>
/// Dynamic session lifecycle on top of <see cref="SessionManager"/> (limits, duplicates, states),
/// <see cref="BrowserEnvironmentPool{TEnvironment}"/> (environment ownership) and <see cref="LayoutSlots"/>
/// (what is shown). Every operation is explicit:
/// - start reserves capacity synchronously, then creates the browser; failures release everything;
/// - stop closes the browser, releases the environment, waits for the browser process when it was the last
///   session in its environment, then releases the profile; sleep is a stop that remembers the intent;
/// - show, move to background, assign and remove change presentation only and never start or stop;
/// - shutdown refuses new starts and stops everything.
/// Profile data is never deleted, moved or modified. All members are UI-thread affine.
/// </summary>
public sealed class SessionOrchestrator<TEnvironment> where TEnvironment : class
{
    private readonly ISessionBrowserHostFactory<TEnvironment> _hosts;
    private readonly IBrowserExitObserver<TEnvironment>? _exitObserver;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public SessionOrchestrator(SessionManager sessions, BrowserEnvironmentPool<TEnvironment> pool, LayoutSlots slots,
        ISessionBrowserHostFactory<TEnvironment> hosts, IBrowserExitObserver<TEnvironment>? exitObserver = null,
        TimeSpan? exitTimeout = null)
    {
        Sessions = sessions;
        Pool = pool;
        Slots = slots;
        _hosts = hosts;
        _exitObserver = exitObserver;
        ExitTimeout = exitTimeout ?? TimeSpan.FromSeconds(5);
    }

    public SessionManager Sessions { get; }
    public BrowserEnvironmentPool<TEnvironment> Pool { get; }
    public LayoutSlots Slots { get; }
    public TimeSpan ExitTimeout { get; }

    public ISessionBrowserHost<TEnvironment>? HostOf(string profileId)
    {
        Sessions.VerifyAccess();
        return _entries.GetValueOrDefault(profileId)?.Host;
    }

    public EnvironmentLease<TEnvironment>? LeaseOf(string profileId)
    {
        Sessions.VerifyAccess();
        return _entries.GetValueOrDefault(profileId)?.Lease;
    }

    /// <summary>Starts a saved profile. Visible sessions take the requested slot, or the first free one.</summary>
    public Task<SessionOperationResult> StartAsync(string profileId, SessionPresence presence = SessionPresence.Background,
        int? slot = null)
    {
        Sessions.VerifyAccess();
        if (slot is int requested && (requested < 0 || requested >= Slots.SlotCount))
            throw new ArgumentOutOfRangeException(nameof(slot)); // before anything is reserved
        SessionStartDecision decision = Sessions.TryBeginStart(profileId, out SessionHandle? handle);
        if (decision != SessionStartDecision.Started)
            return Task.FromResult(new SessionOperationResult(SessionOperationOutcome.Rejected, decision));
        ISessionBrowserHost<TEnvironment> host;
        try
        {
            host = _hosts.Create(handle!.Profile);
        }
        catch (Exception exception)
        {
            // Nothing else was acquired yet; release the reservation so the capacity is not lost.
            handle!.MarkFailed(exception.GetType().Name);
            return Task.FromResult(new SessionOperationResult(SessionOperationOutcome.Failed, Detail: exception.GetType().Name));
        }
        var entry = new Entry(handle, host);
        _entries.Add(profileId, entry);
        entry.Start = StartCoreAsync(entry, presence, slot);
        return entry.Start;
    }

    private async Task<SessionOperationResult> StartCoreAsync(Entry entry, SessionPresence presence, int? slot)
    {
        try
        {
            entry.Lease = await Pool.AcquireAsync(entry.Handle.Profile.Storage);
            if (entry.CancelRequested) throw new OperationCanceledException();
            entry.Host.HostEvent += entry.OnHostEvent;
            await entry.Host.AttachAsync(entry.Lease);
            if (entry.CancelRequested) throw new OperationCanceledException();
            entry.Handle.MarkRunning();
            entry.Host.SetVisible(false);
            if (presence == SessionPresence.Visible)
            {
                // The layout may have shrunk while the browser started; then the first free slot is used.
                SessionOperationResult shown = Show(entry.Handle.Profile.Id, slot < Slots.SlotCount ? slot : null);
                return shown.Succeeded ? shown : new SessionOperationResult(SessionOperationOutcome.Done,
                    SessionStartDecision.Started, "Started in the background: " + shown.Outcome);
            }
            return new SessionOperationResult(SessionOperationOutcome.Done, SessionStartDecision.Started);
        }
        catch (Exception exception)
        {
            entry.Host.HostEvent -= entry.OnHostEvent;
            // A start cancelled by a stop or by shutdown waits, like a stop, for its own browser process to exit
            // (bounded by ExitTimeout), so shutdown never completes while a browser that was still initializing
            // holds its profile folder.
            Task exited = entry.CancelRequested && entry.Lease is { } started && _exitObserver is not null &&
                          Pool.LeaseCount(started.Storage.EnvironmentKey) == 1
                ? _exitObserver.WhenExitedAsync(started.Environment)
                : Task.CompletedTask;
            try { entry.Host.CleanupAfterFailedAttach(); } catch (Exception) { /* best effort; the failure is reported */ }
            try { entry.Host.Close(); } catch (Exception) { }
            entry.Lease?.Dispose();
            if (!exited.IsCompleted)
                entry.ExitWaitTimedOut = await Task.WhenAny(exited, Task.Delay(ExitTimeout)) != exited;
            RemoveEntry(entry);
            Slots.Remove(entry.Handle.Profile.Id);
            if (entry.CancelRequested)
            {
                entry.Handle.BeginStop();
                entry.Handle.MarkStopped();
                return new SessionOperationResult(SessionOperationOutcome.Cancelled);
            }
            entry.Handle.MarkFailed(exception.GetType().Name);
            return new SessionOperationResult(SessionOperationOutcome.Failed, Detail: exception.GetType().Name);
        }
    }

    /// <summary>Stops a session. With <paramref name="sleep"/>, the profile is remembered as sleeping.</summary>
    public async Task<SessionOperationResult> StopAsync(string profileId, bool sleep = false)
    {
        Sessions.VerifyAccess();
        if (!_entries.TryGetValue(profileId, out Entry? entry))
        {
            if (sleep && Sessions.Profiles.Find(profileId) is not null && !Sessions.IsActive(profileId))
            {
                Sessions.MarkSleeping(profileId);
                return new SessionOperationResult(SessionOperationOutcome.Done);
            }
            return new SessionOperationResult(SessionOperationOutcome.NotActive);
        }
        if (entry.Handle.State == SessionState.Starting)
        {
            entry.CancelRequested = true;
            await entry.Start!;
            if (sleep) Sessions.MarkSleeping(profileId);
            return new SessionOperationResult(SessionOperationOutcome.Cancelled);
        }
        if (entry.Stop is not null)
        {
            await entry.Stop;
            if (sleep && !Sessions.IsActive(profileId)) Sessions.MarkSleeping(profileId);
            return new SessionOperationResult(SessionOperationOutcome.Done);
        }
        entry.Stop = StopCoreAsync(entry);
        await entry.Stop;
        if (sleep) Sessions.MarkSleeping(profileId);
        return new SessionOperationResult(SessionOperationOutcome.Done);
    }

    private async Task StopCoreAsync(Entry entry)
    {
        string profileId = entry.Handle.Profile.Id;
        // A faulted session's browser process has already exited (and announced it), so there is nothing to wait for.
        bool alreadyExited = entry.Handle.State == SessionState.Faulted;
        Slots.Remove(profileId);
        entry.Handle.SetPresence(SessionPresence.Background);
        entry.Handle.BeginStop();
        EnvironmentLease<TEnvironment> lease = entry.Lease!;
        // Wait for the browser process only when this session is the last one in its environment; others
        // in a shared environment keep that process alive by design.
        Task exited = !alreadyExited && _exitObserver is not null && Pool.LeaseCount(lease.Storage.EnvironmentKey) == 1
            ? _exitObserver.WhenExitedAsync(lease.Environment)
            : Task.CompletedTask;
        entry.Host.HostEvent -= entry.OnHostEvent;
        try { entry.Host.Close(); } catch (Exception) { }
        lease.Dispose();
        Task finished = await Task.WhenAny(exited, Task.Delay(ExitTimeout));
        entry.ExitWaitTimedOut = finished != exited;
        RemoveEntry(entry); // before the release is announced, so a handler may start the profile again
        entry.Handle.MarkStopped();
    }

    /// <summary>Starts a failed profile again, or restarts a faulted one (its browser process died).</summary>
    public async Task<SessionOperationResult> RetryAsync(string profileId, SessionPresence presence = SessionPresence.Background,
        int? slot = null)
    {
        Sessions.VerifyAccess();
        switch (Sessions.GetStatus(profileId))
        {
            case ProfileSessionStatus.Failed:
                return await StartAsync(profileId, presence, slot);
            case ProfileSessionStatus.Faulted:
                int? previousSlot = Slots.SlotOf(profileId);
                await StopAsync(profileId);
                if (previousSlot >= Slots.SlotCount) previousSlot = null; // the layout shrank meanwhile
                return await StartAsync(profileId, previousSlot is null ? presence : SessionPresence.Visible, slot ?? previousSlot);
            default:
                return new SessionOperationResult(SessionOperationOutcome.NotApplicable);
        }
    }

    /// <summary>
    /// Shows a running session in a slot (the requested one, its current one, or the first free one). A session
    /// already in the requested slot moves to the background. Never starts a session.
    /// </summary>
    public SessionOperationResult Show(string profileId, int? slot = null)
    {
        Sessions.VerifyAccess();
        if (!_entries.TryGetValue(profileId, out Entry? entry) ||
            entry.Handle.State is not (SessionState.Running or SessionState.Faulted))
            return new SessionOperationResult(SessionOperationOutcome.NotActive);
        int? target = slot ?? Slots.SlotOf(profileId) ?? Slots.FirstFreeSlot();
        if (target is not int index) return new SessionOperationResult(SessionOperationOutcome.NoFreeSlot);
        if (index < 0 || index >= Slots.SlotCount) throw new ArgumentOutOfRangeException(nameof(slot));
        string? displaced = Slots[index];
        if (displaced is not null && displaced != profileId) MoveToBackground(displaced);
        Slots.Remove(profileId);
        Slots.Assign(index, profileId);
        entry.Handle.SetPresence(SessionPresence.Visible);
        entry.Host.SetVisible(true);
        return new SessionOperationResult(SessionOperationOutcome.Done, DisplacedProfileId: displaced == profileId ? null : displaced,
            Slot: index);
    }

    public SessionOperationResult AssignToSlot(int slot, string profileId) => Show(profileId, slot);

    /// <summary>Hides a running session; it keeps running and keeps its capacity.</summary>
    public SessionOperationResult MoveToBackground(string profileId)
    {
        Sessions.VerifyAccess();
        if (!_entries.TryGetValue(profileId, out Entry? entry))
            return new SessionOperationResult(SessionOperationOutcome.NotActive);
        Slots.Remove(profileId);
        entry.Handle.SetPresence(SessionPresence.Background);
        entry.Host.SetVisible(false);
        return new SessionOperationResult(SessionOperationOutcome.Done);
    }

    /// <summary>Empties a slot. Its session moves to the background; the profile and the session are kept.</summary>
    public SessionOperationResult RemoveFromSlot(int slot)
    {
        Sessions.VerifyAccess();
        string? profileId = Slots[slot];
        if (profileId is null) return new SessionOperationResult(SessionOperationOutcome.NotApplicable);
        if (!_entries.ContainsKey(profileId))
        {
            Slots.Clear(slot);
            return new SessionOperationResult(SessionOperationOutcome.Done);
        }
        return MoveToBackground(profileId);
    }

    /// <summary>Changes the number of visible slots. Sessions in removed slots move to the background.</summary>
    public IReadOnlyList<string> ResizeLayout(int slotCount)
    {
        Sessions.VerifyAccess();
        IReadOnlyList<string> displaced = Slots.Resize(slotCount);
        foreach (string profileId in displaced)
        {
            if (_entries.TryGetValue(profileId, out Entry? entry))
            {
                entry.Handle.SetPresence(SessionPresence.Background);
                entry.Host.SetVisible(false);
            }
        }
        return displaced;
    }

    /// <summary>Refuses new starts, cancels starting sessions and stops every running one.</summary>
    public async Task<OrchestratorShutdownReport> ShutdownAsync()
    {
        Sessions.VerifyAccess();
        Sessions.BeginShutdown();
        Entry[] entries = _entries.Values.ToArray();
        await Task.WhenAll(entries.Select(entry => StopAsync(entry.Handle.Profile.Id)));
        return new OrchestratorShutdownReport(entries.Length, entries.Count(entry => entry.ExitWaitTimedOut));
    }

    private void RemoveEntry(Entry entry)
    {
        string profileId = entry.Handle.Profile.Id;
        if (_entries.TryGetValue(profileId, out Entry? current) && ReferenceEquals(current, entry)) _entries.Remove(profileId);
    }

    private sealed class Entry
    {
        public Entry(SessionHandle handle, ISessionBrowserHost<TEnvironment> host)
        {
            Handle = handle;
            Host = host;
        }

        public SessionHandle Handle { get; }
        public ISessionBrowserHost<TEnvironment> Host { get; }
        public EnvironmentLease<TEnvironment>? Lease { get; set; }
        public Task<SessionOperationResult>? Start { get; set; }
        public Task? Stop { get; set; }
        public bool CancelRequested { get; set; }
        public bool ExitWaitTimedOut { get; set; }

        public void OnHostEvent(object? sender, BrowserHostEvent hostEvent)
        {
            if (hostEvent == BrowserHostEvent.BrowserProcessExited) Handle.MarkFaulted();
            else if (hostEvent == BrowserHostEvent.Recovered) Handle.MarkRecovered();
        }
    }
}
