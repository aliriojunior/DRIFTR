using PokeQuad.Library;
using PokeQuad.Models;
using PokeQuad.Sessions;

namespace PokeQuad.Workspaces;

public enum ActivationIssue { MissingGame, MissingProfile, AccountMoved, Locked, Busy, Capacity, Position, Shutdown, Failed }
public sealed record ActivationProblem(ActivationIssue Issue, string? ProfileId = null, string? GameId = null);
public sealed record ActivationPlan(IReadOnlyList<ArrangementSession> Reuse, IReadOnlyList<ArrangementSession> Start,
    IReadOnlyList<string> Outside, IReadOnlyList<ActivationProblem> Problems, int RequiredCapacity, int Limit)
{
    public bool CanApply => Problems.All(problem => problem.Issue is
        ActivationIssue.MissingGame or ActivationIssue.MissingProfile or ActivationIssue.AccountMoved);
}

public sealed record ActivationResult(ActivationPlan Plan, int Applied, IReadOnlyList<ActivationProblem> Problems,
    bool Cancelled = false, bool Stale = false)
{
    public bool Succeeded => !Cancelled && !Stale && Problems.Count == 0;
}

/// <summary>UI-thread commands over the live SessionWorkspace and library.</summary>
public sealed class ArrangementActivation<T>(SessionWorkspace<T> workspace, GameLibrary library) where T : class
{
    public bool IsActivating { get; private set; }
    public event EventHandler? Changed;

    /// <summary>
    /// How many planned starts may be in flight at once. 1 (the default, and the only value production uses) starts
    /// one browser at a time, exactly as Phase 4B. Every start still reserves capacity synchronously through the
    /// session manager, so a larger value never exceeds the limit or starts a profile twice.
    /// </summary>
    public int StartConcurrency
    {
        get => _startConcurrency;
        set => _startConcurrency = value is >= 1 and <= 8 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    private int _startConcurrency = 1;

    public SessionArrangement Capture(LayoutMode layout, int selected, int duoFirst, int duoSecond,
        DuoOrientation duoOrientation, ThreeSessionLayout threeLayout, int threeLarge, int? threeOmitted = null,
        ArrangementGrid? grid = null)
    {
        // Read actual slots. A failed start's placeholder never becomes a desired running session. Without a grid
        // the saved arrangement keeps the SOLO-QUAD positions 1-4 (schema 1, readable by every build) and a session
        // in a hidden position above 4 is saved as a background session. A grid (experimental builds only) saves
        // every position it shows, up to its cell count (schema 2).
        int positions = grid?.Cells ?? LayoutSlots.DefaultSlotCount;
        ArrangementSession[] sessions = workspace.Sessions.ActiveSessions
            .Where(handle => handle.State is SessionState.Running or SessionState.Faulted)
            .Select(handle => library.FindProfile(handle.Profile.Id))
            .OfType<LibraryProfile>()
            .Select(profile => new ArrangementSession(profile.Id, profile.GameId,
                workspace.Slots.SlotOf(profile.Id) is int slot && slot < positions ? slot + 1 : null))
            .ToArray();
        // The window can select, and since 2.0.1 show alone, a position above 4 outside a grid (SOLO, or QUAD/DUO/THREE
        // after a grid). Such a position cannot be saved without a grid, so every position field is brought into range;
        // otherwise the whole arrangement is invalid and every checkpoint fails ("Could not read or save workspace data").
        // The session shown there is saved as a background session, like any session above position 4.
        static int Fit(int position, int limit, int fallback) => position >= 1 && position <= limit ? position : fallback;
        int legacy = LayoutSlots.DefaultSlotCount;
        int first = Fit(duoFirst, legacy, 1);
        int second = Fit(duoSecond, legacy, first == 2 ? 1 : 2);
        if (second == first) second = first == 1 ? 2 : 1;
        int large = Fit(threeLarge, legacy, 1);
        int? omitted = threeOmitted is int value && value >= 1 && value <= legacy ? value : null;
        return new(grid is null ? layout : LayoutMode.Quad, grid is null ? Fit(selected, legacy, 1) : Math.Clamp(selected, 1, positions),
            first, second, duoOrientation, threeLayout, large, sessions, omitted, grid);
    }

    public ActivationPlan Plan(SessionArrangement arrangement)
    {
        if (!arrangement.IsValid()) throw new ArgumentException("Invalid session arrangement.", nameof(arrangement));
        SessionManager sessions = workspace.Sessions;
        var reuse = new List<ArrangementSession>();
        var start = new List<ArrangementSession>();
        var problems = new List<ActivationProblem>();
        if (sessions.IsShuttingDown) problems.Add(new(ActivationIssue.Shutdown));
        // A grid needs as many positions as it has cells. Production windows have four, so a grid workspace is
        // refused there as an unavailable position: it never starts anything and never bypasses an entitlement.
        if (arrangement.Grid is { } grid && grid.Cells > Math.Min(workspace.PositionCount, sessions.MaxSessions))
            problems.Add(new(ActivationIssue.Position));
        var desired = new HashSet<string>(StringComparer.Ordinal);
        foreach (ArrangementSession item in arrangement.Sessions)
        {
            LibraryProfile? profile = library.FindProfile(item.ProfileId);
            ActivationIssue? issue = library.FindGame(item.GameId) is null ? ActivationIssue.MissingGame :
                profile is null || sessions.Profiles.Find(item.ProfileId) is null ? ActivationIssue.MissingProfile :
                profile.GameId != item.GameId ? ActivationIssue.AccountMoved : null;
            if (issue is not null)
            {
                problems.Add(new(issue.Value, item.ProfileId, item.GameId));
                continue;
            }
            desired.Add(item.ProfileId);
            var status = sessions.GetStatus(item.ProfileId);
            if (item.Position > Math.Min(workspace.PositionCount, sessions.MaxSessions))
                problems.Add(new(ActivationIssue.Position, item.ProfileId));
            if (status == ProfileSessionStatus.Running)
            {
                reuse.Add(item);
                continue;
            }
            SessionStartDecision decision = sessions.CanStart(item.ProfileId);
            if (decision == SessionStartDecision.ProfileNotEntitled)
                problems.Add(new(ActivationIssue.Locked, item.ProfileId));
            else if (decision == SessionStartDecision.AlreadyActive)
                problems.Add(new(ActivationIssue.Busy, item.ProfileId));
            else if (decision is SessionStartDecision.Started or SessionStartDecision.LimitReached)
                start.Add(item);
        }
        string[] outside = sessions.ActiveSessions.Select(handle => handle.Profile.Id)
            .Where(id => !desired.Contains(id)).ToArray();
        int required = sessions.ActiveCount + start.Count;
        if (required > sessions.MaxSessions) problems.Add(new(ActivationIssue.Capacity));
        return new(reuse, start, outside, problems, required, sessions.MaxSessions);
    }

    public async Task<ActivationResult> ActivateAsync(SessionArrangement arrangement, CancellationToken cancellation,
        ActivationPlan? approved = null, Action? beforePlacement = null, Action<SessionArrangement>? applyLayout = null)
    {
        workspace.Sessions.VerifyAccess();
        ActivationPlan plan = Plan(arrangement);
        if (IsActivating)
            return new(plan, 0, [new(ActivationIssue.Busy)]);
        if (cancellation.IsCancellationRequested)
            return new(plan, 0, plan.Problems, Cancelled: true);
        if (approved is not null && !Equivalent(plan, approved))
            return new(plan, 0, plan.Problems, Stale: true);
        if (!plan.CanApply)
            return new(plan, 0, plan.Problems);

        IsActivating = true;
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
            var problems = plan.Problems.ToList();
            var ready = plan.Reuse.ToList();
            // Batches of StartConcurrency (1 by default: one start at a time, exactly as before). Within a batch every
            // start reserves its capacity synchronously before any browser work, then the batch is awaited together.
            foreach (ArrangementSession[] batch in plan.Start.Chunk(StartConcurrency))
            {
                if (cancellation.IsCancellationRequested || workspace.Sessions.IsShuttingDown)
                    return new(plan, 0, problems, Cancelled: true);
                var launched = new List<(ArrangementSession Item, Task<SessionOperationResult> Start)>();
                foreach (ArrangementSession item in batch)
                {
                    if (library.FindProfile(item.ProfileId)?.GameId != item.GameId)
                    {
                        problems.Add(new(ActivationIssue.MissingProfile, item.ProfileId, item.GameId));
                        continue;
                    }
                    // Start in the background. An attach failure must never displace an existing browser.
                    launched.Add((item, workspace.StartAsync(item.ProfileId, background: true)));
                }
                SessionOperationResult[] results = await Task.WhenAll(launched.Select(entry => entry.Start));
                bool limitReached = false;
                for (int index = 0; index < launched.Count; index++)
                {
                    ArrangementSession item = launched[index].Item;
                    SessionOperationResult result = results[index];
                    if (result.Succeeded)
                        ready.Add(item);
                    else
                        problems.Add(new(result.Decision switch
                        {
                            SessionStartDecision.LimitReached => ActivationIssue.Capacity,
                            SessionStartDecision.ProfileNotEntitled => ActivationIssue.Locked,
                            SessionStartDecision.AlreadyActive => ActivationIssue.Busy,
                            SessionStartDecision.UnknownProfile => ActivationIssue.MissingProfile,
                            SessionStartDecision.ShuttingDown => ActivationIssue.Shutdown,
                            _ => ActivationIssue.Failed
                        }, item.ProfileId));
                    limitReached |= result.Decision == SessionStartDecision.LimitReached;
                }
                if (limitReached) break;
            }

            if (cancellation.IsCancellationRequested || workspace.Sessions.IsShuttingDown)
                return new(plan, 0, problems, Cancelled: true);
            if (workspace.Sessions.ActiveCount > workspace.Sessions.MaxSessions)
            {
                problems.Add(new(ActivationIssue.Capacity));
                return new(plan, 0, problems);
            }
            if (workspace.Sessions.ActiveSessions.Any(handle => handle.State is SessionState.Starting or SessionState.Stopping))
            {
                problems.Add(new(ActivationIssue.Busy));
                return new(plan, 0, problems);
            }
            if (ready.Count == 0 && problems.Count > 0)
                return new(plan, 0, problems);

            beforePlacement?.Invoke();
            int placed = 0;
            foreach (ArrangementSession item in ready)
            {
                SessionOperationResult result;
                if (item.Position is int position)
                {
                    if (position > workspace.Sessions.MaxSessions)
                    {
                        problems.Add(new(ActivationIssue.Position, item.ProfileId));
                        continue;
                    }
                    result = workspace.Show(item.ProfileId, position);
                }
                else
                    result = workspace.MoveToBackground(item.ProfileId);
                if (result.Succeeded) placed++;
                else problems.Add(new(ActivationIssue.Busy, item.ProfileId));
            }
            if (problems.Count == 0)
            {
                // Exact arrangement on success. Unlisted live sessions continue in the background.
                var positions = ready.Select(item => item.Position).ToHashSet();
                for (int position = 1; position <= workspace.PositionCount; position++)
                    if (!positions.Contains(position)) workspace.ClearPosition(position);
            }
            applyLayout?.Invoke(arrangement);
            return new(plan, placed, problems);
        }
        finally
        {
            IsActivating = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool Equivalent(ActivationPlan left, ActivationPlan right) =>
        left.RequiredCapacity == right.RequiredCapacity && left.Limit == right.Limit &&
        left.Reuse.SequenceEqual(right.Reuse) && left.Start.SequenceEqual(right.Start) &&
        left.Outside.SequenceEqual(right.Outside) && left.Problems.SequenceEqual(right.Problems);
}
