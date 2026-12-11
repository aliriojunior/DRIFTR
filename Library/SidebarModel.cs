using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using PokeQuad.Presentation;
using PokeQuad.Resources;
using PokeQuad.Sessions;

namespace PokeQuad.Library;

/// <summary>What the sidebar shows for an account. "Running" means a browser is open; it never means "playing".</summary>
public enum SidebarSessionState
{
    Stopped,
    Starting,
    Running,
    Background,
    Failed,
    Stopping,
    /// <summary>A DRIFTR 1.x account the current plan does not include (FREE uses Account 1 only).</summary>
    Locked
}

public static class SidebarStates
{
    public static SidebarSessionState Map(ProfileSessionStatus status, SessionPresence? presence, bool entitled) => status switch
    {
        ProfileSessionStatus.Starting => SidebarSessionState.Starting,
        ProfileSessionStatus.Running => presence == SessionPresence.Visible ? SidebarSessionState.Running : SidebarSessionState.Background,
        ProfileSessionStatus.Faulted or ProfileSessionStatus.Failed => SidebarSessionState.Failed,
        ProfileSessionStatus.Stopping => SidebarSessionState.Stopping,
        _ => entitled ? SidebarSessionState.Stopped : SidebarSessionState.Locked
    };

    public static string Label(SidebarSessionState state, ProfileSessionStatus status) => state switch
    {
        SidebarSessionState.Stopped => "Saved · not running",
        SidebarSessionState.Starting => "Starting…",
        SidebarSessionState.Running => "Browser open · in layout",
        SidebarSessionState.Background => "Browser open · background",
        SidebarSessionState.Failed => status == ProfileSessionStatus.Faulted ? "Browser stopped unexpectedly" : "Could not start",
        SidebarSessionState.Stopping => "Stopping…",
        SidebarSessionState.Locked => "Included with PRO",
        _ => string.Empty
    };

    public static string Explanation(SidebarSessionState state) => state switch
    {
        SidebarSessionState.Running => "The browser is open and placed in the layout or a pop-out window (it keeps running when DRIFTR is minimized). DRIFTR cannot tell whether the game is progressing.",
        SidebarSessionState.Background => "The browser is open but hidden. It still counts toward your session limit. Hidden pages may run slowly or pause; DRIFTR cannot tell whether the game is progressing.",
        SidebarSessionState.Stopped => "Saved account. No browser is open, so it uses no memory and does not count toward your limit.",
        SidebarSessionState.Failed => "The browser could not run. Retry starts it again; your sign-in data is kept.",
        SidebarSessionState.Locked => "This DRIFTR 1.x account is part of the PRO plan.",
        _ => string.Empty
    };

    /// <summary>
    /// What occupies the plan's session slots, separately from how many browsers really run. A browser that stopped
    /// unexpectedly (Faulted) still holds its slot until it is repaired or stopped, so "4 of 4 in use" can mean
    /// 3 running browsers; failed starts hold no slot.
    /// </summary>
    public static string CapacityDetail(SessionCounts? counts) => CapacityPresentation.Describe(counts, UiLanguage.English);

    /// <summary>Only open browsers count toward the limit: starting, running (shown or background) and stopping.</summary>
    public static bool HoldsCapacity(ProfileSessionStatus status) =>
        status is ProfileSessionStatus.Starting or ProfileSessionStatus.Running or ProfileSessionStatus.Faulted or ProfileSessionStatus.Stopping;
}

public abstract class SidebarRow : INotifyPropertyChanged
{
    public abstract string Key { get; }
    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>Status read by screen readers with the row name (game summary or account status line).</summary>
    public string AccessibleStatus { get => _accessibleStatus; set => Set(ref _accessibleStatus, value); }
    private string _accessibleStatus = string.Empty;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class SidebarGameRow(string gameId) : SidebarRow
{
    private string _name = string.Empty;
    private int _colorIndex;
    private bool _isExpanded = true;
    private string _summary = string.Empty;
    private bool _isBuiltIn;
    private string _address = string.Empty;
    private int _openCount;
    private int _profileCount;
    private string _initials = "?";
    private string _localSummary = string.Empty;

    public override string Key => "game:" + GameId;
    /// <summary>Accounts of this game with an open browser (starting, running, background, stopping).</summary>
    public int OpenCount { get => _openCount; set => Set(ref _openCount, value); }
    public int ProfileCount { get => _profileCount; set => Set(ref _profileCount, value); }
    /// <summary>Two-letter monogram shown on the game's colour (no favicon is fetched).</summary>
    public string Initials { get => _initials; set => Set(ref _initials, value); }
    /// <summary><see cref="Summary"/> in the interface language.</summary>
    public string LocalSummary { get => _localSummary; set => Set(ref _localSummary, value); }
    public string GameId { get; } = gameId;
    public string Name { get => _name; set => Set(ref _name, value); }
    public int ColorIndex { get => _colorIndex; set => Set(ref _colorIndex, value); }
    public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value); }
    public string Summary { get => _summary; set => Set(ref _summary, value); }
    public bool IsBuiltIn { get => _isBuiltIn; set => Set(ref _isBuiltIn, value); }
    public string Address { get => _address; set => Set(ref _address, value); }
}

public sealed class SidebarAccountRow(string profileId) : SidebarRow
{
    private string _name = string.Empty;
    private string _gameId = string.Empty;
    private SidebarSessionState _state;
    private string _statusText = string.Empty;
    private string _explanation = string.Empty;
    private string _placement = string.Empty;
    private bool _isSelected;
    private bool _canStart;
    private bool _canStop;
    private bool _canRetry;
    private bool _isLegacy;
    private string _startBlockedReason = string.Empty;
    private int _accentIndex;
    private bool _isFaulted;
    private string _statusLine = string.Empty;
    private string _explanationText = string.Empty;
    private string _blockedText = string.Empty;
    private string _gameName = string.Empty;
    private int _gameColorIndex;

    public override string Key => "profile:" + ProfileId;
    /// <summary>The browser stopped unexpectedly (it still holds its session slot). Shown as Failed.</summary>
    public bool IsFaulted { get => _isFaulted; set => Set(ref _isFaulted, value); }
    /// <summary>Concise status and placement in the interface language, e.g. "Running · Position 2".</summary>
    public string StatusLine { get => _statusLine; set => Set(ref _statusLine, value); }
    public string ExplanationText { get => _explanationText; set => Set(ref _explanationText, value); }
    /// <summary>Why Start is unavailable, in the interface language. Empty when it can start.</summary>
    public string BlockedText { get => _blockedText; set => Set(ref _blockedText, value); }
    public string GameName { get => _gameName; set => Set(ref _gameName, value); }
    public int GameColorIndex { get => _gameColorIndex; set => Set(ref _gameColorIndex, value); }
    public bool IsOpen => State is SidebarSessionState.Running or SidebarSessionState.Background;
    public string ProfileId { get; } = profileId;
    public string Name { get => _name; set => Set(ref _name, value); }
    public string GameId { get => _gameId; set => Set(ref _gameId, value); }
    public SidebarSessionState State
    {
        get => _state;
        set { if (Set(ref _state, value)) OnPropertyChanged(nameof(IsOpen)); }
    }
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }
    public string Explanation { get => _explanation; set => Set(ref _explanation, value); }
    /// <summary>"Position 2", "Own window", "Background" or empty.</summary>
    public string Placement { get => _placement; set => Set(ref _placement, value); }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public bool CanStart { get => _canStart; set => Set(ref _canStart, value); }
    public bool CanStop { get => _canStop; set => Set(ref _canStop, value); }
    public bool CanRetry { get => _canRetry; set => Set(ref _canRetry, value); }
    public bool IsLegacy { get => _isLegacy; set => Set(ref _isLegacy, value); }
    /// <summary>Why Start is unavailable (limit reached, plan), shown as a tooltip. Empty when it can start.</summary>
    public string StartBlockedReason { get => _startBlockedReason; set => Set(ref _startBlockedReason, value); }
    public int AccentIndex { get => _accentIndex; set => Set(ref _accentIndex, value); }
}

/// <summary>What the sidebar needs to know about sessions, supplied by the window (and by fakes in tests).</summary>
public sealed record SidebarSessionView(
    Func<string, ProfileSessionStatus> Status,
    Func<string, SessionPresence?> Presence,
    Func<string, string> Placement,
    Func<string, SessionStartDecision> CanStart,
    Func<string, bool> Entitled,
    int Active,
    int Limit,
    string? SelectedProfileId,
    SessionCounts? Counts = null);

/// <summary>
/// The sidebar's state as a flat list of game and account rows (flat so the list can virtualise). Refreshing
/// updates existing row objects in place and only inserts, moves or removes rows whose game was expanded,
/// collapsed, added or removed, so scrolling and focus survive a refresh. Rows never own browser controls.
/// </summary>
public sealed class SidebarModel : INotifyPropertyChanged
{
    private readonly Dictionary<string, SidebarRow> _rows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedGames = new(StringComparer.Ordinal);
    private string _planText = string.Empty;
    private string _usageText = string.Empty;
    private string _capacityDetail = string.Empty;
    private int _runningBrowsers;
    private int _active;
    private int _limit;
    private bool _isOverLimit;
    private IReadOnlyList<CapacitySegment> _segments = [];
    private double _usageFraction;
    private bool _limitReached;
    private bool _hasGames;

    public ObservableCollection<SidebarRow> Rows { get; } = [];
    public SidebarAccountRow? FindAccountRow(string id) => _rows.GetValueOrDefault("profile:" + id) as SidebarAccountRow;
    /// <summary>Every game row (also collapsed ones), for the icon rail. Same objects as in <see cref="Rows"/>.</summary>
    public ObservableCollection<SidebarGameRow> GameRows { get; } = [];
    public int Active { get => _active; private set => Set(ref _active, value); }
    public int Limit { get => _limit; private set => Set(ref _limit, value); }
    /// <summary>More sessions are open than the plan includes (after a downgrade). Nothing is stopped automatically.</summary>
    public bool IsOverLimit { get => _isOverLimit; private set => Set(ref _isOverLimit, value); }
    /// <summary>One cell per plan slot (more after a downgrade): running, starting, stopping, faulted or free.</summary>
    public IReadOnlyList<CapacitySegment> Segments { get => _segments; private set => Set(ref _segments, value); }
    /// <summary>Game ids whose group is collapsed (a presentation preference; ids only).</summary>
    public IReadOnlyCollection<string> CollapsedGameIds => _collapsedGames;
    public ResourceSummary Resources { get; } = new();
    public event PropertyChangedEventHandler? PropertyChanged;

    public string PlanText { get => _planText; set => Set(ref _planText, value); }
    public string UsageText { get => _usageText; private set => Set(ref _usageText, value); }
    /// <summary>Running browsers, starting, stopping and faulted ones, and failed starts (which use no slot).</summary>
    public string CapacityDetail { get => _capacityDetail; private set => Set(ref _capacityDetail, value); }
    /// <summary>Browsers that are actually running (shown or in the background). Not the slots in use.</summary>
    public int RunningBrowsers { get => _runningBrowsers; private set => Set(ref _runningBrowsers, value); }
    public double UsageFraction { get => _usageFraction; private set => Set(ref _usageFraction, value); }
    public bool LimitReached { get => _limitReached; private set => Set(ref _limitReached, value); }
    /// <summary>False for an empty library (a new installation, or every game removed): the sidebar invites the first game.</summary>
    public bool HasGames { get => _hasGames; private set => Set(ref _hasGames, value); }
    /// <summary>
    /// No session is open but the library has accounts: the sidebar explains how to start one (▶, double-click, Enter,
    /// menu). It disappears as soon as any session is open. Presentation only.
    /// </summary>
    public bool ShowStartHint { get => _showStartHint; private set => Set(ref _showStartHint, value); }
    private bool _showStartHint;

    public bool IsExpanded(string gameId) => !_collapsedGames.Contains(gameId);

    /// <summary>Expands or collapses a game group. Only rows change: sessions and browsers are not touched.</summary>
    public void SetExpanded(string gameId, bool expanded)
    {
        if (expanded) _collapsedGames.Remove(gameId);
        else _collapsedGames.Add(gameId);
    }

    /// <summary>Restores remembered collapsed groups (from the UI settings). Unknown ids are ignored later.</summary>
    public void RestoreCollapsed(IEnumerable<string> gameIds)
    {
        _collapsedGames.Clear();
        foreach (string id in gameIds) _collapsedGames.Add(id);
    }

    public void Refresh(GameLibrary library, SidebarSessionView sessions)
    {
        UsageText = $"{sessions.Active} of {sessions.Limit} sessions in use";
        CapacityDetail = CapacityPresentation.Describe(sessions.Counts, UiText.Instance.Language);
        RunningBrowsers = sessions.Counts?.Running ?? 0;
        Active = sessions.Active;
        Limit = sessions.Limit;
        IsOverLimit = sessions.Active > sessions.Limit;
        IReadOnlyList<CapacitySegment> segments = CapacityPresentation.Segments(sessions.Counts, sessions.Active, sessions.Limit);
        if (!segments.SequenceEqual(Segments)) Segments = segments;
        UsageFraction = sessions.Limit <= 0 ? 0 : Math.Min(1.0, (double)sessions.Active / sessions.Limit);
        LimitReached = sessions.Active >= sessions.Limit;
        HasGames = library.Games.Count > 0;
        ShowStartHint = sessions.Active == 0 && library.Profiles.Count > 0;
        Resources.SetSessions(sessions.Counts);

        var desired = new List<SidebarRow>();
        var desiredGames = new List<SidebarGameRow>();
        foreach (LibraryGame game in library.Games)
        {
            IReadOnlyList<LibraryProfile> profiles = library.ProfilesOf(game.Id);
            var row = (SidebarGameRow)GetOrAdd("game:" + game.Id, () => new SidebarGameRow(game.Id));
            row.Name = game.DisplayName;
            row.ColorIndex = game.ColorIndex;
            row.IsBuiltIn = game.IsBuiltIn;
            row.Address = game.StartUrl ?? Config.AppConfig.BrowserHomeUrl; // the built-in game without a stored address
            row.IsExpanded = IsExpanded(game.Id);
            int open = profiles.Count(profile => SidebarStates.HoldsCapacity(sessions.Status(profile.Id)));
            row.Summary = profiles.Count == 0 ? "No accounts yet" : $"{open} of {profiles.Count} open";
            row.OpenCount = open;
            row.ProfileCount = profiles.Count;
            row.Initials = GameIdentity.Initials(game.DisplayName);
            row.LocalSummary = profiles.Count == 0 ? UiText.Instance["sidebar.game.summary.none"]
                : open > 0 ? UiText.Instance.Format("sidebar.game.summary", open, profiles.Count)
                : profiles.Count == 1 ? UiText.Instance["sidebar.game.summary.one"]
                : UiText.Instance.Format("sidebar.game.summary.idle", profiles.Count);
            row.AccessibleStatus = row.LocalSummary;
            desired.Add(row);
            desiredGames.Add(row);
            foreach (LibraryProfile profile in profiles)
            {
                var account = (SidebarAccountRow)GetOrAdd("profile:" + profile.Id, () => new SidebarAccountRow(profile.Id));
                Apply(account, profile, sessions);
                account.GameName = game.DisplayName;
                account.GameColorIndex = game.ColorIndex;
                if (row.IsExpanded) desired.Add(account);
            }
        }

        // Rows of collapsed games are kept (not rebuilt) until their account leaves the library.
        var keep = new HashSet<string>(library.Games.Select(game => "game:" + game.Id)
            .Concat(library.Profiles.Select(profile => "profile:" + profile.Id)), StringComparer.Ordinal);
        foreach (string stale in _rows.Keys.Where(key => !keep.Contains(key)).ToArray())
            _rows.Remove(stale);
        Sync(desired);
        SyncGames(desiredGames);
    }

    private static void Apply(SidebarAccountRow row, LibraryProfile profile, SidebarSessionView sessions)
    {
        ProfileSessionStatus status = sessions.Status(profile.Id);
        bool entitled = sessions.Entitled(profile.Id);
        SidebarSessionState state = SidebarStates.Map(status, sessions.Presence(profile.Id), entitled);
        row.Name = profile.DisplayName;
        row.GameId = profile.GameId;
        row.IsLegacy = profile.LegacySlot is not null;
        row.AccentIndex = profile.AccentIndex;
        row.State = state;
        row.StatusText = SidebarStates.Label(state, status);
        row.Explanation = SidebarStates.Explanation(state);
        row.Placement = SidebarStates.HoldsCapacity(status) || state == SidebarSessionState.Failed ? sessions.Placement(profile.Id) : string.Empty;
        row.IsSelected = profile.Id == sessions.SelectedProfileId;
        bool stoppedLike = status is ProfileSessionStatus.NotRunning or ProfileSessionStatus.Sleeping or ProfileSessionStatus.Failed;
        SessionStartDecision decision = stoppedLike ? sessions.CanStart(profile.Id) : SessionStartDecision.AlreadyActive;
        row.CanStart = stoppedLike && status != ProfileSessionStatus.Failed && decision == SessionStartDecision.Started;
        row.CanRetry = state == SidebarSessionState.Failed &&
                       (status == ProfileSessionStatus.Faulted || decision == SessionStartDecision.Started);
        row.CanStop = status is ProfileSessionStatus.Starting or ProfileSessionStatus.Running or ProfileSessionStatus.Faulted;
        row.IsFaulted = status == ProfileSessionStatus.Faulted;
        row.StatusLine = StatePresentation.Line(state, row.IsFaulted, row.Placement);
        row.ExplanationText = StatePresentation.Explanation(state, row.IsFaulted);
        row.AccessibleStatus = row.StatusLine;
        row.BlockedText = !stoppedLike ? string.Empty : StatePresentation.Blocked(decision, sessions.Limit);
        row.StartBlockedReason = !stoppedLike || decision == SessionStartDecision.Started ? string.Empty : decision switch
        {
            SessionStartDecision.LimitReached => $"All {sessions.Limit} sessions are open. Stop one to start this account.",
            SessionStartDecision.ProfileNotEntitled => "This account is included with PRO.",
            SessionStartDecision.ShuttingDown => "DRIFTR is closing.",
            _ => "This account cannot start right now."
        };
    }

    private void SyncGames(IReadOnlyList<SidebarGameRow> desired)
    {
        if (GameRows.SequenceEqual(desired)) return;
        for (int index = 0; index < desired.Count; index++)
        {
            if (index < GameRows.Count && ReferenceEquals(GameRows[index], desired[index])) continue;
            int existing = GameRows.IndexOf(desired[index]);
            if (existing >= 0) GameRows.Move(existing, index);
            else GameRows.Insert(index, desired[index]);
        }
        while (GameRows.Count > desired.Count) GameRows.RemoveAt(GameRows.Count - 1);
    }

    private SidebarRow GetOrAdd(string key, Func<SidebarRow> create)
    {
        if (!_rows.TryGetValue(key, out SidebarRow? row)) _rows[key] = row = create();
        return row;
    }

    // Minimal edits so a virtualised list keeps its containers, scroll position and keyboard focus.
    private void Sync(IReadOnlyList<SidebarRow> desired)
    {
        for (int index = 0; index < desired.Count; index++)
        {
            SidebarRow wanted = desired[index];
            if (index < Rows.Count && ReferenceEquals(Rows[index], wanted)) continue;
            int existing = IndexOf(wanted, index + 1);
            if (existing >= 0) Rows.Move(existing, index);
            else Rows.Insert(index, wanted);
        }
        while (Rows.Count > desired.Count) Rows.RemoveAt(Rows.Count - 1);
    }

    private int IndexOf(SidebarRow row, int from)
    {
        for (int index = from; index < Rows.Count; index++)
            if (ReferenceEquals(Rows[index], row)) return index;
        return -1;
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>
/// The sidebar's resource figures, from <see cref="ResourceSnapshot"/>. Totals cover measured DRIFTR processes (the
/// host and the browser processes WebView2 reports), each counted once. No per-account RAM is shown: processes shared
/// by sessions cannot be split honestly. Every figure follows its own metric's quality: a partial value is shown with
/// its coverage, an unavailable one is never shown as zero.
/// </summary>
public sealed class ResourceSummary : INotifyPropertyChanged
{
    private string _ram = "—";
    private string _commit = "—";
    private string _cpu = "—";
    private string _availability = "Measuring…";
    private bool _isAvailable;
    private bool _isStale;
    private ResourceSnapshot? _last;
    private int _logicalProcessors = Environment.ProcessorCount;
    private ResourceDisplayState _state = ResourceDisplayState.Measuring;
    private string _statusText = string.Empty;
    private string _detailText = string.Empty;
    private string _ramCaption = string.Empty;
    private string _commitCaption = string.Empty;
    private string _cpuValue = "—";
    private string _cpuCaption = string.Empty;
    private double _ramFraction;
    private double _commitFraction;
    private double _cpuFraction;
    private bool _hasRamBar;
    private bool _hasCommitBar;
    private bool _hasCpuBar;
    private int _processes;

    public ResourceSummary() => Relocalize();

    public event PropertyChangedEventHandler? PropertyChanged;

    // ---- presentation (DRIFTR 2.0 Phase 4A): localised texts and bars with a real denominator only.
    public ResourceDisplayState State { get => _state; private set => Set(ref _state, value); }
    /// <summary>"Live", "Measuring…", "Out of date", "Partial" or "Unavailable".</summary>
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    /// <summary>Process count, or why figures are partial, out of date or unavailable.</summary>
    public string DetailText { get => _detailText; private set => Set(ref _detailText, value); }
    /// <summary>"of 32 GB RAM": the working set as a share of installed physical memory.</summary>
    public string RamCaption { get => _ramCaption; private set => Set(ref _ramCaption, value); }
    /// <summary>"of 64 GB commit limit": private commit as a share of the system commit limit (RAM + page file).</summary>
    public string CommitCaption { get => _commitCaption; private set => Set(ref _commitCaption, value); }
    public string CpuValue { get => _cpuValue; private set => Set(ref _cpuValue, value); }
    public string CpuCaption { get => _cpuCaption; private set => Set(ref _cpuCaption, value); }
    public double RamFraction { get => _ramFraction; private set => Set(ref _ramFraction, value); }
    public double CommitFraction { get => _commitFraction; private set => Set(ref _commitFraction, value); }
    public double CpuFraction { get => _cpuFraction; private set => Set(ref _cpuFraction, value); }
    /// <summary>A bar is drawn only when its denominator is known (installed RAM, commit limit, whole CPU).</summary>
    public bool HasRamBar { get => _hasRamBar; private set => Set(ref _hasRamBar, value); }
    public bool HasCommitBar { get => _hasCommitBar; private set => Set(ref _hasCommitBar, value); }
    public bool HasCpuBar { get => _hasCpuBar; private set => Set(ref _hasCpuBar, value); }
    public int Processes { get => _processes; private set => Set(ref _processes, value); }
    /// <summary>"2 running · 1 visible · 1 background" from the session manager's counts (sessions, not memory).</summary>
    public string SessionsText { get => _sessionsText; private set => Set(ref _sessionsText, value); }
    private string _sessionsText = string.Empty;
    private SessionCounts? _counts;

    /// <summary>Takes the session manager's counts for the sessions line. No memory is attributed to sessions.</summary>
    public void SetSessions(SessionCounts? counts)
    {
        _counts = counts;
        SessionsText = SessionsLine(counts, UiText.Instance);
    }

    public static string SessionsLine(SessionCounts? counts, UiText text) =>
        counts is null || counts.Running == 0 && counts.Starting == 0
            ? text["res.sessions.none"]
            : text.Format("res.sessions", counts.Running, counts.Visible, counts.Background);

    /// <summary>Recomputes the localised texts (after a sample, a freshness check or a language change).</summary>
    public void Relocalize()
    {
        UiText text = UiText.Instance;
        SessionsText = SessionsLine(_counts, text);
        ResourceSnapshot? snapshot = _last;
        bool available = IsAvailable && snapshot is not null && snapshot.Status != SampleStatus.Failed;
        Processes = available ? snapshot!.Processes : 0;
        SystemMemoryInfo? system = available ? snapshot!.System : null;
        ResourceUsage? usage = snapshot?.Attribution?.Application;
        long? ram = usage is null ? snapshot?.PrivateWorkingSetBytes : usage.PrivateWorkingSet.Value;
        long? commit = usage is null ? snapshot?.PrivateCommitBytes : usage.PrivateCommit.Value;
        HasRamBar = available && ram.HasValue && system is { PhysicalAvailable: true, TotalPhysicalBytes: > 0 };
        RamFraction = HasRamBar ? Math.Clamp((double)ram!.Value / system!.TotalPhysicalBytes, 0, 1) : 0;
        RamCaption = HasRamBar ? text.Format("res.ofRam", FormatBytes(system!.TotalPhysicalBytes)) : string.Empty;
        HasCommitBar = available && commit.HasValue && system is { CommitAvailable: true, CommitLimitBytes: > 0 };
        CommitFraction = HasCommitBar ? Math.Clamp((double)commit!.Value / system!.CommitLimitBytes, 0, 1) : 0;
        CommitCaption = HasCommitBar ? text.Format("res.ofCommit", FormatBytes(system!.CommitLimitBytes)) : string.Empty;
        string placeholder = Ram == "—" ? "—" : text["res.unavailable"];
        RamDisplay = available && ram is long ramBytes ? FormatBytes(ramBytes) : placeholder;
        CommitDisplay = available && commit is long commitBytes ? FormatBytes(commitBytes) : snapshot is null ? placeholder : text["res.unavailable"];
        string FormatBytes(long bytes) => usage is null ? Bytes(bytes, text.Culture) : BinaryBytes(bytes, text.Culture);
        double? cpu = available ? snapshot!.CpuPercentOfMachine : null;
        ResourceMetric<double>? cpuMetric = available ? usage?.CpuPercentOfMachine : null;
        // CPU needs two samples; before the second one its absence is expected, not a coverage gap.
        bool cpuExpected = available && snapshot!.Attribution?.CpuInterval is not null;
        bool cpuPartial = cpuExpected && cpu is not null && cpuMetric is { Quality: not ResourceQuality.Complete };
        RamQuality = available ? usage?.PrivateWorkingSet.Quality : null;
        CommitQuality = available ? usage?.PrivateCommit.Quality : null;
        CpuQuality = cpuExpected ? cpuMetric?.Quality : null;
        RamCoverageText = Coverage(available ? usage?.PrivateWorkingSet : null);
        CommitCoverageText = Coverage(available ? usage?.PrivateCommit : null);
        CpuCoverageText = cpuExpected && cpuMetric is { } measuredCpu && measuredCpu.Quality != ResourceQuality.Complete
            ? text.Format("res.coverage.partial", measuredCpu.Measured, measuredCpu.Observed) : string.Empty;
        HasCpuBar = cpu is not null;
        CpuFraction = cpu is double percent ? Math.Clamp(percent / 100, 0, 1) : 0;
        CpuValue = cpu is double value ? string.Format(text.Culture, "{0:0.0} %", value) : available ? "—" : Cpu;
        CpuCaption = cpuPartial ? text.Format("res.cpu.partial", cpuMetric!.Value.Measured, cpuMetric.Value.Observed)
            : cpu is not null ? text.Format("res.ofMachine", _logicalProcessors)
            : !available ? string.Empty : cpuExpected ? text["res.unavailable"] : text["res.cpuWaiting"];
        bool cpuGap = cpuExpected && cpuMetric is { Quality: not ResourceQuality.Complete };
        ResourceProcessCensus? census = available ? snapshot!.Attribution?.Census : null;
        CoverageText = census is { Status: ProcessCensusStatus.Completed, AdditionalRows.Length: > 0 }
            ? text.Format("res.census.additional", census.AdditionalRows.Length) : string.Empty;

        State = !IsAvailable
            ? snapshot is null && Ram == "—" ? ResourceDisplayState.Measuring : ResourceDisplayState.Unavailable
            : IsStale ? ResourceDisplayState.Stale
            : snapshot!.Status == SampleStatus.Partial || cpuGap ? ResourceDisplayState.Partial
            : ResourceDisplayState.Live;
        StatusText = State switch
        {
            ResourceDisplayState.Live => text["res.live"],
            ResourceDisplayState.Partial => text["res.partial"],
            ResourceDisplayState.Stale => text["res.stale"],
            ResourceDisplayState.Unavailable => text["res.unavailable"],
            _ => text["res.measuring"]
        };
        int age = MeasuredAt is DateTimeOffset at ? Math.Max(1, (int)(DateTimeOffset.UtcNow - at).TotalSeconds) : 0;
        // The newest incident of a still-active session generation; otherwise the newest earlier one, labelled as such.
        // History is never removed here: the journal keeps it for the Resource Manager.
        AttributedResourceSnapshot? attribution = snapshot?.Attribution;
        BrowserProcessFailure? current = attribution is null ? null : attribution.RecentFailures.LastOrDefault(attribution.IsCurrent);
        BrowserProcessFailure? shown = current ?? attribution?.RecentFailures.LastOrDefault();
        ProcessFailureIsCurrent = current is not null;
        ProcessFailureText = shown is null ? string.Empty
            : text.Format(shown.RecoveredAt is not null ? "res.failure.recovered"
                    : current is null && attribution!.IsLiveGeneration(shown) ? "res.failure.recorded"
                    : current is null ? "res.failure.previous"
                    : shown.At.ToLocalTime().Date == DateTimeOffset.Now.Date ? "res.failure.latest" : "res.failure.latest.dated",
                text[$"res.failure.{shown.Category}"], IncidentTime(shown.At, text.Culture));
        DetailText = State switch
        {
            ResourceDisplayState.Stale => text.Format("res.stale.detail", age),
            ResourceDisplayState.Partial when usage is not null && snapshot!.Status != SampleStatus.Partial && cpuMetric is { } gap
                => text.Format("res.cpu.partial.detail", gap.Measured, gap.Observed),
            ResourceDisplayState.Partial when usage is not null => text["res.counters.partial"],
            ResourceDisplayState.Partial => text.Format("res.partial.detail", snapshot!.InaccessibleProcesses, snapshot.Processes),
            ResourceDisplayState.Unavailable => text["res.unavailable.detail"],
            ResourceDisplayState.Live => snapshot!.Processes == 1 ? text["res.processes.one"] : text.Format("res.processes", snapshot.Processes),
            _ => string.Empty
        };
    }
    /// <summary>Same local day: time only; otherwise date and time, so an old incident never looks like today's.</summary>
    internal static string IncidentTime(DateTimeOffset at, IFormatProvider culture) =>
        at.ToLocalTime().Date == DateTimeOffset.Now.Date ? at.ToLocalTime().ToString("t", culture) : at.ToLocalTime().ToString("g", culture);

    private string Coverage(ResourceMetric<long>? metric) => metric is { Quality: not ResourceQuality.Complete } partial
        ? UiText.Instance.Format("res.coverage.partial", partial.Measured, partial.Observed) : string.Empty;

    // ---- per-metric quality (Phase 5D.1). Null before a sample or when no figure is available.
    public ResourceQuality? RamQuality { get => _ramQuality; private set => Set(ref _ramQuality, value); }
    public ResourceQuality? CommitQuality { get => _commitQuality; private set => Set(ref _commitQuality, value); }
    /// <summary>Null until CPU can be measured (it needs two samples).</summary>
    public ResourceQuality? CpuQuality { get => _cpuQuality; private set => Set(ref _cpuQuality, value); }
    /// <summary>"Measured 20 of 21 processes" when the figure covers only part of the processes; otherwise empty.</summary>
    public string RamCoverageText { get => _ramCoverageText; private set => Set(ref _ramCoverageText, value); }
    public string CommitCoverageText { get => _commitCoverageText; private set => Set(ref _commitCoverageText, value); }
    public string CpuCoverageText { get => _cpuCoverageText; private set => Set(ref _cpuCoverageText, value); }
    /// <summary>Verified WebView2 helper processes outside WebView2's process lists (not included in the totals).</summary>
    public string CoverageText { get => _coverageText; private set => Set(ref _coverageText, value); }
    /// <summary>True when <see cref="ProcessFailureText"/> describes an incident of a still-active session generation.</summary>
    public bool ProcessFailureIsCurrent { get => _processFailureIsCurrent; private set => Set(ref _processFailureIsCurrent, value); }
    private ResourceQuality? _ramQuality, _commitQuality, _cpuQuality;
    private string _ramCoverageText = string.Empty, _commitCoverageText = string.Empty, _cpuCoverageText = string.Empty,
        _coverageText = string.Empty;
    private bool _processFailureIsCurrent;

    /// <summary>When the figures shown were measured; null before the first sample.</summary>
    public DateTimeOffset? MeasuredAt { get; private set; }
    public string ProcessFailureText { get => _processFailureText; private set => Set(ref _processFailureText, value); }
    private string _processFailureText = string.Empty;
    /// <summary>True when the newest figures are older than expected (sampling is delayed). The old numbers stay, labelled.</summary>
    public bool IsStale { get => _isStale; private set => Set(ref _isStale, value); }
    public string Ram { get => _ram; private set => Set(ref _ram, value); }
    /// <summary>Private working set formatted in the interface language (what the UI shows; <see cref="Ram"/> stays English).</summary>
    public string RamDisplay { get => _ramDisplay; private set => Set(ref _ramDisplay, value); }
    public string CommitDisplay { get => _commitDisplay; private set => Set(ref _commitDisplay, value); }
    private string _ramDisplay = "—";
    private string _commitDisplay = "—";
    public string Commit { get => _commit; private set => Set(ref _commit, value); }
    public string Cpu { get => _cpu; private set => Set(ref _cpu, value); }
    public string Availability { get => _availability; private set => Set(ref _availability, value); }
    public bool IsAvailable { get => _isAvailable; private set => Set(ref _isAvailable, value); }

    /// <summary>Updates the texts. Returns true if anything visible changed (so the UI repaints only then).</summary>
    public bool Apply(ResourceSnapshot? snapshot, int logicalProcessors)
    {
        (string ram, string commit, string cpu, string availability, bool available) = Format(snapshot, logicalProcessors);
        bool changed = ram != Ram || commit != Commit || cpu != Cpu || availability != Availability || available != IsAvailable;
        Ram = ram;
        Commit = commit;
        Cpu = cpu;
        Availability = availability;
        IsAvailable = available;
        MeasuredAt = snapshot?.At;
        IsStale = false;
        _last = snapshot;
        _logicalProcessors = Math.Max(1, logicalProcessors);
        Relocalize();
        return changed;
    }

    /// <summary>
    /// Labels the figures as out of date when no new sample arrived within <paramref name="maxAge"/> (for example a
    /// measurement is stuck). Returns true if the label changed. The numbers are kept but never presented as current.
    /// </summary>
    public bool CheckFreshness(DateTimeOffset now, TimeSpan maxAge)
    {
        if (MeasuredAt is not DateTimeOffset at || !IsAvailable) return false;
        TimeSpan age = now - at;
        if (age >= TimeSpan.Zero && age <= maxAge) return false;
        bool changed = !IsStale;
        IsStale = true;
        Availability = $"Out of date: last measured {Math.Max(1, (int)age.TotalSeconds)} s ago.";
        Relocalize();
        return changed;
    }

    /// <summary>Measurement could not start (for example the counters are not accessible): say so, show no numbers.</summary>
    public void MarkUnavailable()
    {
        IsStale = false;
        Ram = Commit = Cpu = "Unavailable";
        Availability = "Resource measurement is unavailable on this computer.";
        IsAvailable = false;
        _last = null;
        Relocalize();
    }

    public static (string Ram, string Commit, string Cpu, string Availability, bool Available) Format(ResourceSnapshot? snapshot, int logicalProcessors)
    {
        if (snapshot is null) return ("—", "—", "—", "Measuring…", false);
        if (snapshot.Status == SampleStatus.Failed)
            return ("Unavailable", "Unavailable", "Unavailable", "Resource measurement is unavailable right now.", false);
        string cpu = snapshot.CpuPercentOfMachine is double percent
            ? $"{percent:0.0} % of all {logicalProcessors} logical processors"
            : "Measuring… (needs two samples)";
        string availability = snapshot.Status == SampleStatus.Partial
            ? $"Partial: {snapshot.InaccessibleProcesses} of {snapshot.Processes} processes could not be read."
            : snapshot.Processes == 1 ? "1 measured DRIFTR process." : $"{snapshot.Processes} measured DRIFTR processes, each counted once.";
        if (snapshot.Attribution is not AttributedResourceSnapshot attributed)
            return (Bytes(snapshot.PrivateWorkingSetBytes), Bytes(snapshot.PrivateCommitBytes), cpu, availability, true);
        ResourceUsage usage = attributed.Application;
        return (usage.PrivateWorkingSet.Value is long ram ? BinaryBytes(ram, System.Globalization.CultureInfo.InvariantCulture) : "Unavailable",
            usage.PrivateCommit.Value is long commit ? BinaryBytes(commit, System.Globalization.CultureInfo.InvariantCulture) : "Unavailable",
            attributed.CpuInterval is not null && attributed.Application.CpuPercentOfMachine.Value is null ? "Unavailable" : cpu,
            snapshot.Status == SampleStatus.Partial ? "Some process counters or browser groups are unavailable." : availability, true);
    }

    private static string BinaryBytes(long bytes, IFormatProvider culture) => bytes >= 1L << 30
        ? string.Format(culture, "{0:0.00} GiB", bytes / (double)(1L << 30))
        : string.Format(culture, "{0:0} MiB", bytes / (double)(1L << 20));

    public static string Bytes(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):0.00} GB"
        : $"{bytes / (double)(1L << 20):0} MB";

    public static string Bytes(long bytes, IFormatProvider culture) => bytes >= 1L << 30
        ? string.Format(culture, "{0:0.00} GB", bytes / (double)(1L << 30))
        : string.Format(culture, "{0:0} MB", bytes / (double)(1L << 20));

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public enum ResourceDisplayState
{
    Measuring,
    Live,
    Partial,
    Stale,
    Unavailable
}
