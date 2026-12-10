namespace PokeQuad.Sessions;

/// <summary>
/// The window's commands for sessions and layout positions, on top of <see cref="SessionOrchestrator{TEnvironment}"/>.
/// Every UI path (sidebar, panel Retry, top bar, repair, entitlement changes) uses these methods, so every start
/// goes through the orchestrator and therefore through the session manager's entitlement and capacity checks.
///
/// Positions are the 1-4 places of the SOLO, DUO, THREE and QUAD layouts (the top bar's 1-4 buttons):
/// - a position shows a running session (the orchestrator's <see cref="LayoutSlots"/>), or
/// - it is reserved for a profile that is starting, or whose start failed (so its panel can show progress or the
///   error and Retry in place), or
/// - it is empty.
/// Moving a session into or out of a position never starts or stops it. Stopping a session clears its position.
/// UI-thread affine, like the orchestrator.
/// </summary>
public sealed class SessionWorkspace<TEnvironment> where TEnvironment : class
{
    private readonly Dictionary<string, int> _reserved = new(StringComparer.Ordinal);

    public SessionWorkspace(SessionOrchestrator<TEnvironment> orchestrator)
    {
        Orchestrator = orchestrator;
        orchestrator.Sessions.SessionStateChanged += (_, _) => Raise();
    }

    public SessionOrchestrator<TEnvironment> Orchestrator { get; }
    public SessionManager Sessions => Orchestrator.Sessions;
    public LayoutSlots Slots => Orchestrator.Slots;
    public int PositionCount => Slots.SlotCount;

    /// <summary>Raised after any session or position change. Handlers re-render; they must not assume a cause.</summary>
    public event EventHandler? Changed;

    /// <summary>The profile shown (or about to be shown) at a 1-based position.</summary>
    public string? ProfileAt(int position)
    {
        CheckPosition(position);
        return Slots[position - 1] ?? _reserved.FirstOrDefault(item => item.Value == position).Key;
    }

    public int? PositionOf(string profileId) =>
        Slots.SlotOf(profileId) is int slot ? slot + 1 : _reserved.TryGetValue(profileId, out int position) ? position : null;

    public bool IsReserved(string profileId) => _reserved.ContainsKey(profileId);

    public int? FirstEmptyPosition(int maxPosition)
    {
        for (int position = 1; position <= Math.Min(maxPosition, PositionCount); position++)
            if (ProfileAt(position) is null) return position;
        return null;
    }

    /// <summary>
    /// Starts a saved profile. With a position it is shown there (displacing a running session to the background);
    /// without one it takes the first empty position up to <paramref name="maxVisiblePositions"/>, or runs in the
    /// background. Refusals (limit, entitlement, duplicate, shutdown) come from the session manager.
    /// </summary>
    public async Task<SessionOperationResult> StartAsync(string profileId, int? position = null, int maxVisiblePositions = 4,
        bool background = false)
    {
        Sessions.VerifyAccess();
        if (position is int requested) CheckPosition(requested);
        int? target = background ? null : position ?? FirstEmptyPosition(maxVisiblePositions);
        SessionStartDecision decision = Sessions.CanStart(profileId);
        if (decision != SessionStartDecision.Started)
            return new SessionOperationResult(SessionOperationOutcome.Rejected, decision);
        if (target is int reserve) Reserve(profileId, reserve);
        SessionOperationResult result = await Orchestrator.StartAsync(profileId,
            target is null ? SessionPresence.Background : SessionPresence.Visible, target - 1);
        AfterStart(profileId, result);
        return result;
    }

    /// <summary>Starts a failed profile again, or restarts a faulted one, in the position it had.</summary>
    public async Task<SessionOperationResult> RetryAsync(string profileId)
    {
        Sessions.VerifyAccess();
        int? position = PositionOf(profileId);
        ProfileSessionStatus status = Sessions.GetStatus(profileId);
        if (status is not (ProfileSessionStatus.Failed or ProfileSessionStatus.Faulted))
            return new SessionOperationResult(SessionOperationOutcome.NotApplicable);
        if (position is int reserve) Reserve(profileId, reserve);
        SessionOperationResult result = await Orchestrator.RetryAsync(profileId,
            position is null ? SessionPresence.Background : SessionPresence.Visible, position - 1);
        AfterStart(profileId, result);
        return result;
    }

    /// <summary>
    /// Stops a session and releases its capacity. The profile and its browser data are kept. With
    /// <paramref name="keepPosition"/> (Repair Session), the position stays reserved for the same profile so the
    /// restart returns to it; a later start of another profile may still take that position.
    /// </summary>
    public async Task<SessionOperationResult> StopAsync(string profileId, bool keepPosition = false)
    {
        Sessions.VerifyAccess();
        int? position = keepPosition ? PositionOf(profileId) : null;
        bool hadReservation = _reserved.Remove(profileId);
        SessionOperationResult result = await Orchestrator.StopAsync(profileId);
        if (position is int keep && ProfileAt(keep) is null) _reserved[profileId] = keep;
        if (hadReservation || result.Succeeded || position is not null) Raise();
        return result;
    }

    /// <summary>Shows a running session at a position. The session there moves to the background; nothing stops.</summary>
    public SessionOperationResult Show(string profileId, int position)
    {
        Sessions.VerifyAccess();
        CheckPosition(position);
        string? reservedThere = _reserved.FirstOrDefault(item => item.Value == position).Key;
        if (reservedThere is not null && reservedThere != profileId &&
            Sessions.GetStatus(reservedThere) is ProfileSessionStatus.Starting)
            return new SessionOperationResult(SessionOperationOutcome.NotApplicable, Detail: "position-starting");
        SessionOperationResult result = Orchestrator.Show(profileId, position - 1);
        if (result.Succeeded)
        {
            if (reservedThere is not null && reservedThere != profileId) _reserved.Remove(reservedThere);
            _reserved.Remove(profileId);
            Raise();
        }
        return result;
    }

    /// <summary>Empties a position. A running session there keeps running in the background.</summary>
    public SessionOperationResult ClearPosition(int position)
    {
        Sessions.VerifyAccess();
        CheckPosition(position);
        string? reservedThere = _reserved.FirstOrDefault(item => item.Value == position).Key;
        if (reservedThere is not null && Sessions.GetStatus(reservedThere) is not ProfileSessionStatus.Starting)
        {
            _reserved.Remove(reservedThere);
            Raise();
            return new SessionOperationResult(SessionOperationOutcome.Done);
        }
        SessionOperationResult result = Orchestrator.RemoveFromSlot(position - 1);
        if (result.Succeeded) Raise();
        return result;
    }

    /// <summary>Moves a running session out of its position into the background.</summary>
    public SessionOperationResult MoveToBackground(string profileId)
    {
        Sessions.VerifyAccess();
        bool hadReservation = _reserved.Remove(profileId);
        SessionOperationResult result = Orchestrator.MoveToBackground(profileId);
        if (hadReservation || result.Succeeded) Raise();
        return result;
    }

    /// <summary>Forgets a failed profile's place, for example when its library entry is removed.</summary>
    public void ForgetPosition(string profileId)
    {
        if (_reserved.Remove(profileId)) Raise();
    }

    public Task<OrchestratorShutdownReport> ShutdownAsync()
    {
        _reserved.Clear();
        return Orchestrator.ShutdownAsync();
    }

    private void AfterStart(string profileId, SessionOperationResult result)
    {
        // A failed start keeps its position reserved so its panel shows the error and Retry where it was;
        // everything else releases the reservation (the slot now records a running session, if any).
        if (result.Outcome != SessionOperationOutcome.Failed) _reserved.Remove(profileId);
        Raise();
    }

    private void Reserve(string profileId, int position)
    {
        foreach (string other in _reserved.Where(item => item.Value == position && item.Key != profileId).Select(item => item.Key).ToArray())
            if (Sessions.GetStatus(other) is not ProfileSessionStatus.Starting) _reserved.Remove(other);
        _reserved[profileId] = position;
        Raise();
    }

    private void CheckPosition(int position)
    {
        if (position < 1 || position > PositionCount) throw new ArgumentOutOfRangeException(nameof(position));
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);
}
