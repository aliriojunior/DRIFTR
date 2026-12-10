namespace PokeQuad.Workspaces;

public enum StartupDisposition { Legacy, Empty, Activate, ManualRetry, MissingTarget, Unreadable }
public sealed record StartupRequest(StartupDisposition Disposition, SessionArrangement? Arrangement = null);

/// <summary>Persists the attempt before any start. A killed process leaves a manual-retry target on disk.</summary>
internal sealed class StartupRestoration(ArrangementCatalog catalog)
{
    private ArrangementRead<RestorationState>? _read;
    public RestorationState State => _read?.Value ?? RestorationState.Default;

    public StartupRequest Load()
    {
        _read = catalog.Restoration.Read();
        return GetRequest();
    }

    public StartupRequest GetRequest()
    {
        if (_read?.Status is ArrangementReadStatus.Future or ArrangementReadStatus.Damaged)
            return new(StartupDisposition.Unreadable);
        if (State.InterruptedAttempt is not null)
            return new(StartupDisposition.ManualRetry, State.RetryArrangement);

        if (State.Mode == StartupMode.Legacy)
            return new(_read?.Status == ArrangementReadStatus.Recovered ? StartupDisposition.Unreadable : StartupDisposition.Legacy);
        if (State.Mode == StartupMode.Empty) return new(StartupDisposition.Empty);

        ArrangementRead<WorkspaceList>? workspaces = State.Mode == StartupMode.OpenWorkspace ? catalog.Workspaces : null;
        if (workspaces?.Status is ArrangementReadStatus.Future or ArrangementReadStatus.Damaged)
            return new(StartupDisposition.Unreadable);
        SessionArrangement? target = State.Mode == StartupMode.RestoreLast
            ? State.Last
            : workspaces?.Value.Items.FirstOrDefault(item => item.Id == State.WorkspaceId)?.Arrangement;
        if (target is null) return new(StartupDisposition.MissingTarget);
        return new(_read?.Status == ArrangementReadStatus.Recovered || workspaces?.Status == ArrangementReadStatus.Recovered
            ? StartupDisposition.ManualRetry : StartupDisposition.Activate, target);
    }

    public void Configure(StartupMode mode, string? workspaceId)
    {
        _read = catalog.Restoration.Update(current => current with
        {
            Mode = mode, WorkspaceId = workspaceId, InterruptedAttempt = null, RetryArrangement = null
        }, Baseline());
    }

    public Guid Begin(SessionArrangement target)
    {
        Guid attempt = Guid.NewGuid();
        _read = catalog.Restoration.Update(current => current with
        {
            InterruptedAttempt = attempt, RetryArrangement = target
        }, Baseline());
        return attempt;
    }

    public void Finish(Guid attempt, SessionArrangement? captured = null)
    {
        if (State.InterruptedAttempt != attempt) throw new ArrangementConflictException();
        _read = catalog.Restoration.Update(current => current with
        {
            Last = captured ?? current.Last, InterruptedAttempt = null, RetryArrangement = null
        }, Baseline());
    }

    public void Checkpoint(SessionArrangement arrangement, Guid? completedAttempt = null)
    {
        if (_read is null || _read.Status is ArrangementReadStatus.Damaged or ArrangementReadStatus.Future ||
            State.InterruptedAttempt != completedAttempt) return;
        _read = catalog.Restoration.Update(current => current with
        {
            Last = arrangement,
            RetryArrangement = completedAttempt is null ? null : arrangement
        }, _read);
    }

    private ArrangementRead<RestorationState> Baseline() =>
        _read ?? throw new InvalidOperationException("Load startup settings before changing them.");
}
