using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using PokeQuad.Library;
using PokeQuad.Resources;
using PokeQuad.Sessions;

namespace PokeQuad.Presentation;

/// <summary>Display identity of a game in the library (name and monogram), resolved locally.</summary>
public sealed record ResourceGameIdentity(string Name, string Initials, int ColorIndex);

/// <summary>
/// Read-only names and capacity for the Resource Manager. Implementations only look up the local library model:
/// nothing here starts, stops or creates a session or browser.
/// </summary>
public interface IResourceDirectory
{
    string? AccountName(string profileId);
    ResourceGameIdentity? Game(string gameId);
    /// <summary>The plan's concurrent session capacity (FREE 1, PRO 4, PRO_LIFETIME 4, or an experimental fixture).</summary>
    int SessionLimit { get; }
    /// <summary>Accounts saved in the library (most of them not running). Used only for a count; never instantiated.</summary>
    int SavedAccounts { get; }
}

public enum ResourceSortKey { Name, Ram, Commit, Cpu }

public enum ResourcePressureState { Unknown, Normal, Elevated, High }

/// <summary>One point of a trend chart. A null value is a gap (never a zero); <see cref="Partial"/> marks partial coverage.</summary>
public readonly record struct TrendPoint(double SecondsAgo, double? Value, bool Partial);

public abstract class ResourceItemBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>One running (or starting, stopping or faulted) account. Keyed by profile ID; the same object is reused on every sample.</summary>
public sealed class ResourceAccountItem(string profileId) : ResourceItemBase
{
    public string ProfileId { get; } = profileId;
    public string Name { get => _name; internal set => Set(ref _name, value); }
    public string GameId { get => _gameId; internal set => Set(ref _gameId, value); }
    public string GameName { get => _gameName; internal set => Set(ref _gameName, value); }
    public int GameColorIndex { get => _gameColorIndex; internal set => Set(ref _gameColorIndex, value); }
    public SessionState Lifecycle { get => _lifecycle; internal set => Set(ref _lifecycle, value); }
    /// <summary>Lifecycle label (Starting, Running, Background, Failed, Stopping): never a measurement quality.</summary>
    public string LifecycleText { get => _lifecycleText; internal set => Set(ref _lifecycleText, value); }
    /// <summary>"Visible" or "Background" for running sessions; empty otherwise.</summary>
    public string PresenceText { get => _presenceText; internal set => Set(ref _presenceText, value); }
    public bool IsRunning { get => _isRunning; internal set => Set(ref _isRunning, value); }
    public bool IsVisible { get => _isVisible; internal set => Set(ref _isVisible, value); }
    public long? Ram { get => _ram; internal set => Set(ref _ram, value); }
    public long? Commit { get => _commit; internal set => Set(ref _commit, value); }
    public double? Cpu { get => _cpu; internal set => Set(ref _cpu, value); }
    public string RamText { get => _ramText; internal set => Set(ref _ramText, value); }
    public string CommitText { get => _commitText; internal set => Set(ref _commitText, value); }
    public string CpuText { get => _cpuText; internal set => Set(ref _cpuText, value); }
    public int Processes { get => _processes; internal set => Set(ref _processes, value); }
    public string ProcessesText { get => _processesText; internal set => Set(ref _processesText, value); }
    public ResourceQuality Quality { get => _quality; internal set => Set(ref _quality, value); }
    public string QualityText { get => _qualityText; internal set => Set(ref _qualityText, value); }
    public string QualityDetail { get => _qualityDetail; internal set => Set(ref _qualityDetail, value); }
    public bool HasIncident { get => _hasIncident; internal set => Set(ref _hasIncident, value); }
    public string IncidentText { get => _incidentText; internal set => Set(ref _incidentText, value); }
    public string AccessibleName { get => _accessibleName; internal set => Set(ref _accessibleName, value); }
    internal Guid SessionId { get; set; }
    internal Guid? EnvironmentId { get; set; }

    private string _name = string.Empty, _gameId = string.Empty, _gameName = string.Empty, _lifecycleText = string.Empty,
        _presenceText = string.Empty, _ramText = "—", _commitText = "—", _cpuText = "—", _processesText = string.Empty,
        _qualityText = string.Empty, _qualityDetail = string.Empty, _incidentText = string.Empty, _accessibleName = string.Empty;
    private int _gameColorIndex, _processes;
    private SessionState _lifecycle;
    private bool _isRunning, _isVisible, _hasIncident;
    private long? _ram, _commit;
    private double? _cpu;
    private ResourceQuality _quality = ResourceQuality.Unavailable;
}

/// <summary>One game with at least one active account. Keyed by game ID; expansion survives every update.</summary>
public sealed class ResourceGameItem(string gameId) : ResourceItemBase
{
    public string GameId { get; } = gameId;
    public string Name { get => _name; internal set => Set(ref _name, value); }
    public string Initials { get => _initials; internal set => Set(ref _initials, value); }
    public int ColorIndex { get => _colorIndex; internal set => Set(ref _colorIndex, value); }
    public int Running { get => _running; internal set => Set(ref _running, value); }
    public int Visible { get => _visible; internal set => Set(ref _visible, value); }
    public int Background { get => _background; internal set => Set(ref _background, value); }
    public string SessionsText { get => _sessionsText; internal set => Set(ref _sessionsText, value); }
    public long? Ram { get => _ram; internal set => Set(ref _ram, value); }
    public long? Commit { get => _commit; internal set => Set(ref _commit, value); }
    public double? Cpu { get => _cpu; internal set => Set(ref _cpu, value); }
    public string RamText { get => _ramText; internal set => Set(ref _ramText, value); }
    public string CommitText { get => _commitText; internal set => Set(ref _commitText, value); }
    public string CpuText { get => _cpuText; internal set => Set(ref _cpuText, value); }
    public ResourceQuality Quality { get => _quality; internal set => Set(ref _quality, value); }
    public string QualityText { get => _qualityText; internal set => Set(ref _qualityText, value); }
    public string QualityDetail { get => _qualityDetail; internal set => Set(ref _qualityDetail, value); }
    public int Incidents { get => _incidents; internal set => Set(ref _incidents, value); }
    public string IncidentText { get => _incidentText; internal set => Set(ref _incidentText, value); }
    public string AccessibleName { get => _accessibleName; internal set => Set(ref _accessibleName, value); }
    public string ExpandText { get => _expandText; internal set => Set(ref _expandText, value); }

    /// <summary>Expanded state is a presentation preference held by the model (by game ID), not by the visual tree.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (Set(ref _isExpanded, value)) ExpandedChanged?.Invoke(this, value); }
    }

    /// <summary>Visible account rows of this game (filtered and sorted); the same items as the flat account list.</summary>
    public ObservableCollection<ResourceAccountItem> Accounts { get; } = [];
    internal event Action<ResourceGameItem, bool>? ExpandedChanged;

    private string _name = string.Empty, _initials = "?", _sessionsText = string.Empty, _ramText = "—", _commitText = "—",
        _cpuText = "—", _qualityText = string.Empty, _qualityDetail = string.Empty, _incidentText = string.Empty,
        _accessibleName = string.Empty, _expandText = string.Empty;
    private int _colorIndex, _running, _visible, _background, _incidents;
    private long? _ram, _commit;
    private double? _cpu;
    private ResourceQuality _quality = ResourceQuality.Unavailable;
    private bool _isExpanded = true;
}

/// <summary>A labelled usage line in Diagnostics (host, browser subtotal, shared, unattributed, census).</summary>
public sealed class ResourceBreakdownItem(string key) : ResourceItemBase
{
    public string Key { get; } = key;
    public string Label { get => _label; internal set => Set(ref _label, value); }
    public string Detail { get => _detail; internal set => Set(ref _detail, value); }
    public string RamText { get => _ramText; internal set => Set(ref _ramText, value); }
    public string CommitText { get => _commitText; internal set => Set(ref _commitText, value); }
    public string CpuText { get => _cpuText; internal set => Set(ref _cpuText, value); }
    public string ProcessesText { get => _processesText; internal set => Set(ref _processesText, value); }
    public string QualityText { get => _qualityText; internal set => Set(ref _qualityText, value); }
    private string _label = string.Empty, _detail = string.Empty, _ramText = "—", _commitText = "—", _cpuText = "—",
        _processesText = string.Empty, _qualityText = string.Empty;
}

/// <summary>A process incident. Current incidents belong to a still-active session generation; the rest are history.</summary>
public sealed class ResourceIncidentItem(string key) : ResourceItemBase
{
    public string Key { get; } = key;
    public string TimeText { get => _timeText; internal set => Set(ref _timeText, value); }
    public string CategoryText { get => _categoryText; internal set => Set(ref _categoryText, value); }
    public string AccountText { get => _accountText; internal set => Set(ref _accountText, value); }
    public bool IsCurrent { get => _isCurrent; internal set => Set(ref _isCurrent, value); }
    public string StateText { get => _stateText; internal set => Set(ref _stateText, value); }
    private string _timeText = string.Empty, _categoryText = string.Empty, _accountText = string.Empty, _stateText = string.Empty;
    private bool _isCurrent;
}

/// <summary>A contained monitoring fault (names only, never a message or a stack trace).</summary>
public sealed class ResourceFaultItem(string key) : ResourceItemBase
{
    public string Key { get; } = key;
    public string Text { get => _text; internal set => Set(ref _text, value); }
    public string Detail { get => _detail; internal set => Set(ref _detail, value); }
    private string _text = string.Empty, _detail = string.Empty;
}

/// <summary>
/// The Resource Manager's read-only view of the monitor's schema-2 snapshots (Phase 5D.2). It never samples, polls,
/// creates sessions or browsers, or changes policy. It holds one <see cref="IResourceSnapshotFeed.Sampled"/>
/// subscription and one <see cref="IResourceSnapshotFeed.Ticked"/> subscription (freshness, on the monitor's own
/// cadence) while attached, and none after <see cref="Detach"/>. Rows are keyed by game and profile ID and updated in
/// place, so expansion, selection and scroll position survive every sample.
/// </summary>
public sealed class ResourceManagerModel : ResourceItemBase, IDisposable
{
    /// <summary>The sidebar's threshold: three missed five-second intervals.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(16);
    /// <summary>A measurement time this far ahead of the clock is not trusted as current.</summary>
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromSeconds(2);
    /// <summary>Width of the trend charts: the monitor's bounded history (24 samples of 5 s).</summary>
    public static readonly TimeSpan TrendWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan TrendGap = TimeSpan.FromSeconds(8);

    private readonly IResourceSnapshotFeed? _feed;
    private readonly Resources.Policy.ResourcePolicyService? _policy;
    private readonly IResourceDirectory _directory;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, ResourceAccountItem> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ResourceGameItem> _games = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ResourceBreakdownItem> _breakdown = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ResourceBreakdownItem> _censusRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ResourceIncidentItem> _incidents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ResourceFaultItem> _faults = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private ResourceSnapshot? _snapshot;
    private IReadOnlyList<ResourceSnapshot> _history = [];
    private string? _selectedProfileId;
    private bool _syncing;
    private bool _attached;

    public ResourceManagerModel(IResourceSnapshotFeed? feed, IResourceDirectory directory, Func<DateTimeOffset>? clock = null,
        Resources.Policy.ResourcePolicyService? policy = null,
        Resources.Policy.ResourceControlPreferences? preferences = null,
        Func<Resources.Policy.ResourceControlPreferences, bool>? savePreferences = null)
    {
        _feed = feed;
        _policy = policy;
        _directory = directory;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        Shadow = new ShadowPolicyModel(policy, directory);
        Controls = new ResourceControlsModel(policy, preferences, savePreferences);
        Render();
    }

    /// <summary>Phase 5E.1 shadow-mode policy diagnostics (read-only). Attached and detached with this model.</summary>
    public ShadowPolicyModel Shadow { get; }
    public ResourceControlsModel Controls { get; }

    // ------------------------------------------------------------------ lifecycle

    public bool IsAttached => _attached;

    /// <summary>Subscribes once (idempotent) and shows the latest snapshot and history immediately.</summary>
    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        UiText.Instance.LanguageChanged += OnLanguageChanged;
        if (_feed is not null)
        {
            _feed.Sampled += OnSampled;
            _feed.Ticked += OnTicked;
        }
        Apply(_feed?.Latest, _feed?.History);
        Shadow.Attach(followLanguage: false);
        if (_policy is not null) _policy.Changed += OnPolicyChanged;
    }

    /// <summary>Removes every subscription (idempotent). Monitoring itself is not affected.</summary>
    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        UiText.Instance.LanguageChanged -= OnLanguageChanged;
        if (_feed is not null)
        {
            _feed.Sampled -= OnSampled;
            _feed.Ticked -= OnTicked;
        }
        Shadow.Detach();
        if (_policy is not null) _policy.Changed -= OnPolicyChanged;
    }

    public void Dispose() => Detach();

    private void OnSampled(object? sender, ResourceSnapshot snapshot) => Apply(snapshot, _feed?.History);
    private void OnTicked(object? sender, EventArgs e) => CheckFreshness();
    private void OnPolicyChanged(object? sender, EventArgs e) => RefreshControls();
    private void OnLanguageChanged(object? sender, EventArgs e) { Render(); Shadow.Render(); Controls.ErrorKeyForLanguageChange(); }
    internal void RefreshControls() => Controls.Render(Attributed, _clock());

    /// <summary>Applies a snapshot and the bounded history it belongs to. Public for synthetic fixtures and tests.</summary>
    public void Apply(ResourceSnapshot? snapshot, IReadOnlyList<ResourceSnapshot>? history = null)
    {
        _snapshot = snapshot;
        _history = history ?? (snapshot is null ? [] : [snapshot]);
        Render();
    }

    /// <summary>Re-evaluates freshness only (no list work). Returns true when the stale state changed.</summary>
    public bool CheckFreshness()
    {
        bool before = IsStale;
        UpdateFreshness(UiText.Instance);
        if (_policy is null) RefreshControls();
        return before != IsStale;
    }

    // ------------------------------------------------------------------ overview

    public ResourceDisplayState State { get => _state; private set => Set(ref _state, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string FreshnessText { get => _freshnessText; private set => Set(ref _freshnessText, value); }
    public bool IsStale { get => _isStale; private set => Set(ref _isStale, value); }
    public DateTimeOffset? MeasuredAt { get => _measuredAt; private set => Set(ref _measuredAt, value); }
    public string RamText { get => _ramText; private set => Set(ref _ramText, value); }
    public string RamDetail { get => _ramDetail; private set => Set(ref _ramDetail, value); }
    public ResourceQuality? RamQuality { get => _ramQuality; private set => Set(ref _ramQuality, value); }
    public string CommitText { get => _commitText; private set => Set(ref _commitText, value); }
    public string CommitDetail { get => _commitDetail; private set => Set(ref _commitDetail, value); }
    public ResourceQuality? CommitQuality { get => _commitQuality; private set => Set(ref _commitQuality, value); }
    public string CpuText { get => _cpuText; private set => Set(ref _cpuText, value); }
    public string CpuDetail { get => _cpuDetail; private set => Set(ref _cpuDetail, value); }
    public ResourceQuality? CpuQuality { get => _cpuQuality; private set => Set(ref _cpuQuality, value); }
    public int Running { get => _running; private set => Set(ref _running, value); }
    public int Visible { get => _visible; private set => Set(ref _visible, value); }
    public int Background { get => _background; private set => Set(ref _background, value); }
    public int SessionLimit { get => _sessionLimit; private set => Set(ref _sessionLimit, value); }
    public string SessionsText { get => _sessionsText; private set => Set(ref _sessionsText, value); }
    public string CapacityText { get => _capacityText; private set => Set(ref _capacityText, value); }
    public string CoverageText { get => _coverageText; private set => Set(ref _coverageText, value); }
    public string ScopeText { get => _scopeText; private set => Set(ref _scopeText, value); }
    public string IncidentSummary { get => _incidentSummary; private set => Set(ref _incidentSummary, value); }
    public IReadOnlyList<TrendPoint> RamTrend { get => _ramTrend; private set => Set(ref _ramTrend, value); }
    public IReadOnlyList<TrendPoint> CpuTrend { get => _cpuTrend; private set => Set(ref _cpuTrend, value); }
    public double RamTrendMaximum { get => _ramTrendMaximum; private set => Set(ref _ramTrendMaximum, value); }
    public double CpuTrendMaximum { get => _cpuTrendMaximum; private set => Set(ref _cpuTrendMaximum, value); }
    public string RamTrendText { get => _ramTrendText; private set => Set(ref _ramTrendText, value); }
    /// <summary>The RAM chart's top gridline, in the same binary units as the figures.</summary>
    public string RamTrendScaleText { get => _ramTrendScaleText; private set => Set(ref _ramTrendScaleText, value); }
    public string CpuTrendText { get => _cpuTrendText; private set => Set(ref _cpuTrendText, value); }

    // ------------------------------------------------------------------ system memory

    public string TotalRamText { get => _totalRamText; private set => Set(ref _totalRamText, value); }
    public string AvailableRamText { get => _availableRamText; private set => Set(ref _availableRamText, value); }
    public string UsedRamText { get => _usedRamText; private set => Set(ref _usedRamText, value); }
    public double UsedRamFraction { get => _usedRamFraction; private set => Set(ref _usedRamFraction, value); }
    public bool HasUsedRamBar { get => _hasUsedRamBar; private set => Set(ref _hasUsedRamBar, value); }
    public string SystemCommitText { get => _systemCommitText; private set => Set(ref _systemCommitText, value); }
    public string CommitLimitText { get => _commitLimitText; private set => Set(ref _commitLimitText, value); }
    public double SystemCommitFraction { get => _systemCommitFraction; private set => Set(ref _systemCommitFraction, value); }
    public bool HasSystemCommitBar { get => _hasSystemCommitBar; private set => Set(ref _hasSystemCommitBar, value); }
    public ResourcePressureState Pressure { get => _pressure; private set => Set(ref _pressure, value); }
    public string PressureText { get => _pressureText; private set => Set(ref _pressureText, value); }
    public string PressureDetail { get => _pressureDetail; private set => Set(ref _pressureDetail, value); }

    // ------------------------------------------------------------------ lists

    /// <summary>Visible game groups (filtered, sorted). Bounded by the active sessions, never by the saved library.</summary>
    public ObservableCollection<ResourceGameItem> Games { get; } = [];
    /// <summary>Visible account rows across all games (filtered, sorted).</summary>
    public ObservableCollection<ResourceAccountItem> Accounts { get; } = [];
    /// <summary>Every active account row (unfiltered), for tests and the probe.</summary>
    public IReadOnlyCollection<ResourceAccountItem> AllAccounts => _accounts.Values;
    public IReadOnlyCollection<ResourceGameItem> AllGames => _games.Values;

    public string SearchText
    {
        get => _searchText;
        set { if (Set(ref _searchText, value ?? string.Empty)) RenderLists(UiText.Instance); }
    }

    public ResourceSortKey SortKey { get => _sortKey; private set => Set(ref _sortKey, value); }
    public bool SortDescending { get => _sortDescending; private set => Set(ref _sortDescending, value); }

    /// <summary>Sorts by a column. Choosing the current column again reverses the direction; a new column starts with
    /// its natural direction (names A→Z, figures largest first).</summary>
    public void SortBy(ResourceSortKey key, bool? descending = null)
    {
        bool direction = descending ?? (key == SortKey ? !SortDescending : key != ResourceSortKey.Name);
        SortKey = key;
        SortDescending = direction;
        UiText text = UiText.Instance;
        SortText = SortLabel(text);
        RenderLists(text);
    }

    public string SortText { get => _sortText; private set => Set(ref _sortText, value); }

    public ResourceAccountItem? SelectedAccount
    {
        get => _selectedAccount;
        set
        {
            // A row leaving the visible list (filter, stop) must not erase the user's choice.
            if (_syncing && value is null) return;
            if (Set(ref _selectedAccount, value)) _selectedProfileId = value?.ProfileId;
        }
    }

    public bool HasSessions { get => _hasSessions; private set => Set(ref _hasSessions, value); }
    public bool HasResults { get => _hasResults; private set => Set(ref _hasResults, value); }
    public string EmptyText { get => _emptyText; private set => Set(ref _emptyText, value); }
    public string NotRunningText { get => _notRunningText; private set => Set(ref _notRunningText, value); }

    // ------------------------------------------------------------------ diagnostics

    public ObservableCollection<ResourceBreakdownItem> Breakdown { get; } = [];
    public ObservableCollection<ResourceBreakdownItem> CensusRows { get; } = [];
    public ObservableCollection<ResourceIncidentItem> Incidents { get; } = [];
    public ObservableCollection<ResourceFaultItem> Faults { get; } = [];
    public string MeasuredProcessesText { get => _measuredProcessesText; private set => Set(ref _measuredProcessesText, value); }
    public string RamCoverageText { get => _ramCoverageText; private set => Set(ref _ramCoverageText, value); }
    public string CommitCoverageText { get => _commitCoverageText; private set => Set(ref _commitCoverageText, value); }
    public string CpuCoverageText { get => _cpuCoverageText; private set => Set(ref _cpuCoverageText, value); }
    public string DiscoveryText { get => _discoveryText; private set => Set(ref _discoveryText, value); }
    public CensusFreshness CensusFreshness { get => _censusFreshness; private set => Set(ref _censusFreshness, value); }
    public string CensusStatusText { get => _censusStatusText; private set => Set(ref _censusStatusText, value); }
    public string CensusCountsText { get => _censusCountsText; private set => Set(ref _censusCountsText, value); }
    public string CensusUsageText { get => _censusUsageText; private set => Set(ref _censusUsageText, value); }
    public string CensusNote { get => _censusNote; private set => Set(ref _censusNote, value); }
    public bool HasIncidents { get => _hasIncidents; private set => Set(ref _hasIncidents, value); }
    public string IncidentsEmptyText { get => _incidentsEmptyText; private set => Set(ref _incidentsEmptyText, value); }
    private string _incidentsEmptyText = string.Empty;
    public bool HasFaults { get => _hasFaults; private set => Set(ref _hasFaults, value); }
    public string FaultsText { get => _faultsText; private set => Set(ref _faultsText, value); }

    /// <summary>True only while the authorized experimental lane can optimize sessions.</summary>
    public bool PoliciesActive => _policy?.ActualView is
        { Mode: not Resources.Policy.PolicyMode.Performance, Disabled: false, LockedOut: false, ApiUnsupported: false, ShutDown: false };

    // ------------------------------------------------------------------ rendering

    private void Render()
    {
        UiText text = UiText.Instance;
        SortText = SortLabel(text);
        RenderOverview(text);
        RenderSystem(text);
        RenderRows(text);
        RenderLists(text);
        RenderDiagnostics(text);
        UpdateFreshness(text);
        RefreshControls();
    }

    private AttributedResourceSnapshot? Attributed =>
        _snapshot is { Status: not SampleStatus.Failed, Attribution: AttributedResourceSnapshot attributed } ? attributed : null;

    private void RenderOverview(UiText text)
    {
        AttributedResourceSnapshot? a = Attributed;
        CultureInfo culture = text.Culture;
        MeasuredAt = _snapshot?.At;
        SessionLimit = _directory.SessionLimit;
        RunningResourceSessions sessions = a?.Sessions ?? default;
        Running = sessions.Running;
        Visible = sessions.Visible;
        Background = sessions.Background;
        SessionsText = a is null ? "—" : Running == 0 ? text["res.sessions.none"]
            : text.Format("res.sessions", Running, Visible, Background);
        CapacityText = text.Format("rm.capacity.value", Running, SessionLimit);

        ResourceUsage? app = a?.Application;
        RamText = MetricValue(app?.PrivateWorkingSet, culture);
        RamQuality = app?.PrivateWorkingSet.Quality;
        RamDetail = app is null ? string.Empty : QualityLine(app.PrivateWorkingSet.Quality, app.PrivateWorkingSet.Measured, app.PrivateWorkingSet.Observed, text);
        CommitText = MetricValue(app?.PrivateCommit, culture);
        CommitQuality = app?.PrivateCommit.Quality;
        CommitDetail = app is null ? string.Empty : QualityLine(app.PrivateCommit.Quality, app.PrivateCommit.Measured, app.PrivateCommit.Observed, text);
        (CpuText, CpuDetail, CpuQuality) = CpuPresentation(a, app?.CpuPercentOfMachine, text, overall: true);
        ScopeText = a is null ? string.Empty : app!.Processes == 1 ? text["res.processes.one"] : text.Format("res.processes", app.Processes);
        CoverageText = a is null ? string.Empty
            : a.Coverage.IsComplete && app!.PrivateWorkingSet.Quality == ResourceQuality.Complete && app.PrivateCommit.Quality == ResourceQuality.Complete
                ? text["rm.coverage.complete"]
                : text.Format("rm.coverage.partialSummary", a.Coverage.EnvironmentsEnumerated, a.Coverage.Environments);
        int current = a?.CurrentFailures.Length ?? 0;
        IncidentSummary = current == 0 ? string.Empty : current == 1 ? text["rm.incidents.current.one"] : text.Format("rm.incidents.current", current);

        RenderTrends(text);
    }

    private void RenderTrends(UiText text)
    {
        CultureInfo culture = text.Culture;
        DateTimeOffset? latest = _history.Count > 0 ? _history[^1].At : null;
        var ram = new List<TrendPoint>(_history.Count);
        var cpu = new List<TrendPoint>(_history.Count);
        foreach (ResourceSnapshot sample in _history)
        {
            double ago = latest is DateTimeOffset end ? Math.Max(0, (end - sample.At).TotalSeconds) : 0;
            if (ago > TrendWindow.TotalSeconds) continue;
            ResourceUsage? usage = sample is { Status: not SampleStatus.Failed, Attribution: { } attributed } ? attributed.Application : null;
            ResourceMetric<long>? ws = usage?.PrivateWorkingSet;
            ram.Add(new(ago, ws?.Value is long bytes ? bytes / (double)(1L << 20) : null, ws is { Quality: not ResourceQuality.Complete }));
            ResourceMetric<double>? load = usage?.CpuPercentOfMachine;
            cpu.Add(new(ago, load?.Value, load is { Quality: not ResourceQuality.Complete }));
        }
        RamTrend = ram;
        CpuTrend = cpu;
        double ramPeak = ram.Where(point => point.Value.HasValue).Select(point => point.Value!.Value).DefaultIfEmpty(0).Max();
        double cpuPeak = cpu.Where(point => point.Value.HasValue).Select(point => point.Value!.Value).DefaultIfEmpty(0).Max();
        // The RAM axis rounds in GiB once it passes 1 GiB, so its label reads "10 GiB", not "20000 MiB".
        double ramTop = Math.Max(64, ramPeak * 1.15);
        RamTrendMaximum = ramTop >= 1024 ? NiceCeiling(ramTop / 1024) * 1024 : NiceCeiling(ramTop);
        RamTrendScaleText = RamTrendMaximum >= 1024
            ? (RamTrendMaximum / 1024).ToString("0.#", culture) + " GiB"
            : RamTrendMaximum.ToString("0", culture) + " MiB";
        CpuTrendMaximum = Math.Min(100, NiceCeiling(Math.Max(5, cpuPeak * 1.25)));
        RamTrendText = TrendSummary(ram, value => BinaryBytes((long)(value * (1L << 20)), culture), text, "rm.trend.ram");
        CpuTrendText = TrendSummary(cpu, value => Percent(value, culture), text, "rm.trend.cpu");
    }

    private static string TrendSummary(List<TrendPoint> points, Func<double, string> format, UiText text, string key)
    {
        double[] values = [.. points.Where(point => point.Value.HasValue).Select(point => point.Value!.Value)];
        int gaps = points.Count(point => !point.Value.HasValue);
        if (values.Length == 0) return text.Format(key + ".none", points.Count);
        return text.Format(key, format(values.Min()), format(values.Max()), values.Length, gaps);
    }

    /// <summary>The next 1, 2 or 5 × 10ⁿ above the value: stable axes, no jitter on every sample.</summary>
    internal static double NiceCeiling(double value)
    {
        if (value <= 0 || double.IsNaN(value) || double.IsInfinity(value)) return 1;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (double step in new[] { 1, 2, 5, 10 })
            if (step * magnitude >= value) return step * magnitude;
        return 10 * magnitude;
    }

    private void RenderSystem(UiText text)
    {
        CultureInfo culture = text.Culture;
        SystemMemoryInfo? system = _snapshot?.Status == SampleStatus.Failed ? null : _snapshot?.System;
        string na = text["res.unavailable"];
        bool physical = system is { PhysicalAvailable: true, TotalPhysicalBytes: > 0 };
        bool commit = system is { CommitAvailable: true, CommitLimitBytes: > 0 };
        TotalRamText = physical ? BinaryBytes(system!.TotalPhysicalBytes, culture) : na;
        AvailableRamText = physical ? BinaryBytes(system!.AvailablePhysicalBytes, culture) : na;
        long used = physical ? Math.Max(0, system!.TotalPhysicalBytes - system.AvailablePhysicalBytes) : 0;
        UsedRamText = physical ? BinaryBytes(used, culture) : na;
        HasUsedRamBar = physical;
        UsedRamFraction = physical ? Math.Clamp((double)used / system!.TotalPhysicalBytes, 0, 1) : 0;
        SystemCommitText = commit ? BinaryBytes(system!.CommitChargeBytes, culture) : na;
        CommitLimitText = commit ? BinaryBytes(system!.CommitLimitBytes, culture) : na;
        HasSystemCommitBar = commit;
        SystemCommitFraction = commit ? Math.Clamp((double)system!.CommitChargeBytes / system.CommitLimitBytes, 0, 1) : 0;
        // Only the snapshot's nullable classification: unknown is never shown as Normal.
        MemoryPressure? pressure = _snapshot is null || _snapshot.Status == SampleStatus.Failed ? null
            : _snapshot.Attribution is { } attributed ? attributed.Pressure : _snapshot.Pressure;
        Pressure = pressure switch
        {
            MemoryPressure.Normal => ResourcePressureState.Normal,
            MemoryPressure.Elevated => ResourcePressureState.Elevated,
            MemoryPressure.High => ResourcePressureState.High,
            _ => ResourcePressureState.Unknown
        };
        PressureText = text[$"rm.pressure.{Pressure}"];
        PressureDetail = text[$"rm.pressure.{Pressure}.detail"];
    }

    private void RenderRows(UiText text)
    {
        AttributedResourceSnapshot? a = Attributed;
        CultureInfo culture = text.Culture;
        ImmutableArray<BrowserProcessFailure> current = a?.CurrentFailures ?? [];
        var seenAccounts = new HashSet<string>(StringComparer.Ordinal);
        foreach (ResourceAccountRow row in a?.Accounts ?? [])
        {
            ResourceSessionOwner session = row.Session;
            if (!seenAccounts.Add(session.ProfileId)) continue;
            if (!_accounts.TryGetValue(session.ProfileId, out ResourceAccountItem? item))
                _accounts[session.ProfileId] = item = new ResourceAccountItem(session.ProfileId);
            ResourceGameIdentity? game = _directory.Game(session.GameId);
            item.Name = _directory.AccountName(session.ProfileId) ?? text["rm.account.unknown"];
            item.GameId = session.GameId;
            item.GameName = game?.Name ?? text["rm.game.unknown"];
            item.GameColorIndex = game?.ColorIndex ?? 0;
            item.SessionId = session.SessionId;
            item.EnvironmentId = session.EnvironmentId;
            item.Lifecycle = session.State;
            item.IsRunning = session.State == SessionState.Running;
            item.IsVisible = item.IsRunning && session.Presence == SessionPresence.Visible;
            item.LifecycleText = LifecycleLabel(session.State, session.Presence, text);
            item.PresenceText = item.IsRunning ? text[item.IsVisible ? "rm.presence.visible" : "rm.presence.background"] : string.Empty;
            ApplyUsage(row.Usage, row.AttributionQuality, a!, text, culture,
                (ram, commit, cpu) => { item.Ram = ram; item.Commit = commit; item.Cpu = cpu; },
                (ramText, commitText, cpuText) => { item.RamText = ramText; item.CommitText = commitText; item.CpuText = cpuText; });
            item.Processes = row.Usage.Processes;
            item.ProcessesText = row.Usage.Processes == 1 ? text["rm.processes.one"] : text.Format("rm.processes", row.Usage.Processes);
            item.Quality = RowQuality(row.Usage, row.AttributionQuality, a!);
            item.QualityText = QualityLabel(item.Quality, text);
            item.QualityDetail = row.Usage.Processes == 0 && item.Quality == ResourceQuality.Complete
                ? text["rm.quality.emptyEnvironment"] : MetricsDetail(row.Usage, row.AttributionQuality, a!, text);
            BrowserProcessFailure? incident = current.LastOrDefault(failure => failure.SessionId == session.SessionId && failure.EnvironmentId == session.EnvironmentId);
            item.HasIncident = incident is not null;
            item.IncidentText = incident is null ? string.Empty
                : text.Format("rm.incident.row", text[$"res.failure.{incident.Category}"], ResourceSummary.IncidentTime(incident.At, culture));
            item.AccessibleName = text.Format("rm.account.accessible", item.Name, item.GameName, item.LifecycleText,
                item.RamText, item.CommitText, item.CpuText, item.QualityText) + (item.HasIncident ? " · " + item.IncidentText : string.Empty);
        }
        foreach (string gone in _accounts.Keys.Where(key => !seenAccounts.Contains(key)).ToArray()) _accounts.Remove(gone);

        var seenGames = new HashSet<string>(StringComparer.Ordinal);
        foreach (ResourceGameRow row in a?.Games ?? [])
        {
            if (!seenGames.Add(row.GameId)) continue;
            if (!_games.TryGetValue(row.GameId, out ResourceGameItem? item))
            {
                _games[row.GameId] = item = new ResourceGameItem(row.GameId) { IsExpanded = !_collapsed.Contains(row.GameId) };
                item.ExpandedChanged += OnGameExpandedChanged;
            }
            ResourceGameIdentity? game = _directory.Game(row.GameId);
            item.Name = game?.Name ?? text["rm.game.unknown"];
            item.Initials = game?.Initials ?? GameIdentity.Initials(item.Name);
            item.ColorIndex = game?.ColorIndex ?? 0;
            item.Running = row.Sessions.Running;
            item.Visible = row.Sessions.Visible;
            item.Background = row.Sessions.Background;
            int notRunning = _accounts.Values.Count(account => account.GameId == row.GameId && !account.IsRunning);
            item.SessionsText = text.Format("rm.game.sessions", row.Sessions.Running, row.Sessions.Visible, row.Sessions.Background)
                + (notRunning > 0 ? " · " + text.Format("rm.game.notRunning", notRunning) : string.Empty);
            ApplyUsage(row.Usage, row.AttributionQuality, a!, text, culture,
                (ram, commit, cpu) => { item.Ram = ram; item.Commit = commit; item.Cpu = cpu; },
                (ramText, commitText, cpuText) => { item.RamText = ramText; item.CommitText = commitText; item.CpuText = cpuText; });
            item.Quality = RowQuality(row.Usage, row.AttributionQuality, a!);
            item.QualityText = QualityLabel(item.Quality, text);
            item.QualityDetail = MetricsDetail(row.Usage, row.AttributionQuality, a!, text);
            item.Incidents = _accounts.Values.Count(account => account.GameId == row.GameId && account.HasIncident);
            item.IncidentText = item.Incidents == 0 ? string.Empty : item.Incidents == 1 ? text["rm.incidents.current.one"] : text.Format("rm.incidents.current", item.Incidents);
            item.ExpandText = text[item.IsExpanded ? "rm.collapse" : "rm.expand"];
            item.AccessibleName = text.Format("rm.game.accessible", item.Name, item.SessionsText, item.RamText, item.CommitText, item.CpuText, item.QualityText);
        }
        foreach (string gone in _games.Keys.Where(key => !seenGames.Contains(key)).ToArray())
        {
            _games[gone].ExpandedChanged -= OnGameExpandedChanged;
            _games.Remove(gone);
        }

        int saved = Math.Max(0, _directory.SavedAccounts - _accounts.Values.Count);
        NotRunningText = saved == 0 ? string.Empty : saved == 1 ? text["rm.saved.one"] : text.Format("rm.saved", saved);
    }

    private void OnGameExpandedChanged(ResourceGameItem game, bool expanded)
    {
        if (expanded) _collapsed.Remove(game.GameId);
        else _collapsed.Add(game.GameId);
        game.ExpandText = UiText.Instance[expanded ? "rm.collapse" : "rm.expand"];
    }

    /// <summary>
    /// A row's measurement quality combines its attribution quality with each metric's own quality (CPU only once it
    /// can be measured): Complete only when everything is complete, Unavailable only when nothing was measured.
    /// </summary>
    internal static ResourceQuality RowQuality(ResourceUsage usage, ResourceQuality attribution, AttributedResourceSnapshot snapshot)
    {
        var qualities = new List<ResourceQuality> { attribution, usage.PrivateWorkingSet.Quality, usage.PrivateCommit.Quality };
        if (snapshot.CpuInterval is not null) qualities.Add(usage.CpuPercentOfMachine.Quality);
        if (qualities.All(quality => quality == ResourceQuality.Complete)) return ResourceQuality.Complete;
        bool anyValue = usage.PrivateWorkingSet.Value is not null || usage.PrivateCommit.Value is not null || usage.CpuPercentOfMachine.Value is not null;
        return anyValue ? ResourceQuality.Partial : ResourceQuality.Unavailable;
    }

    /// <summary>Per-metric detail for a row's tooltip, e.g. "RAM: Partial · 1 of 2 processes measured · Commit: Complete".</summary>
    private static string MetricsDetail(ResourceUsage usage, ResourceQuality attribution, AttributedResourceSnapshot snapshot, UiText text)
    {
        string Line(string key, ResourceQuality quality, int measured, int observed) =>
            text.Format("rm.metric.line", text[key], QualityLine(quality, measured, observed, text));
        var parts = new List<string>
        {
            Line("rm.ram", usage.PrivateWorkingSet.Quality, usage.PrivateWorkingSet.Measured, usage.PrivateWorkingSet.Observed),
            Line("rm.commit", usage.PrivateCommit.Quality, usage.PrivateCommit.Measured, usage.PrivateCommit.Observed),
            snapshot.CpuInterval is null ? text.Format("rm.metric.line", text["rm.cpu"], text["res.cpuWaiting"])
                : Line("rm.cpu", usage.CpuPercentOfMachine.Quality, usage.CpuPercentOfMachine.Measured, usage.CpuPercentOfMachine.Observed)
        };
        if (attribution != ResourceQuality.Complete) parts.Add(text["rm.quality.attribution." + attribution]);
        return string.Join(" · ", parts);
    }

    private static void ApplyUsage(ResourceUsage usage, ResourceQuality quality, AttributedResourceSnapshot snapshot, UiText text,
        CultureInfo culture, Action<long?, long?, double?> values, Action<string, string, string> texts)
    {
        long? ram = usage.PrivateWorkingSet.Value;
        long? commit = usage.PrivateCommit.Value;
        double? cpu = snapshot.CpuInterval is null ? null : usage.CpuPercentOfMachine.Value;
        values(ram, commit, cpu);
        texts(ram is long r ? BinaryBytes(r, culture) : "—", commit is long c ? BinaryBytes(c, culture) : "—",
            cpu is double p ? Percent(p, culture) : snapshot.CpuInterval is null ? "…" : "—");
    }

    // ------------------------------------------------------------------ search, sort, keyed sync

    private void RenderLists(UiText text)
    {
        string query = SearchText.Trim();
        CompareInfo compare = text.Culture.CompareInfo;
        bool Matches(string value) => query.Length == 0 ||
            compare.IndexOf(value, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

        var visibleAccounts = new List<ResourceAccountItem>();
        var visibleGames = new List<ResourceGameItem>();
        var byGame = _accounts.Values.ToLookup(account => account.GameId, StringComparer.Ordinal);
        foreach (ResourceGameItem game in _games.Values)
        {
            bool gameMatches = Matches(game.Name);
            List<ResourceAccountItem> accounts = [.. byGame[game.GameId].Where(account => gameMatches || Matches(account.Name))];
            if (accounts.Count == 0 && !(gameMatches && query.Length == 0)) continue;
            accounts.Sort(AccountComparer(text));
            _syncing = true;
            try { Sync(game.Accounts, accounts); }
            finally { _syncing = false; }
            visibleGames.Add(game);
            visibleAccounts.AddRange(accounts);
        }
        // Accounts whose game row is missing (never expected) still appear in the flat list.
        visibleAccounts.AddRange(_accounts.Values.Where(account => !_games.ContainsKey(account.GameId) && (Matches(account.Name) || Matches(account.GameName))));
        visibleGames.Sort(GameComparer(text));
        visibleAccounts.Sort(AccountComparer(text));

        _syncing = true;
        try
        {
            Sync(Games, visibleGames);
            Sync(Accounts, visibleAccounts);
        }
        finally { _syncing = false; }

        // The user's choice is kept by profile ID. While its row is filtered out the list shows no selection; when the
        // row returns the selection is raised again so the list reselects it.
        ResourceAccountItem? selected = _selectedProfileId is string id ? Accounts.FirstOrDefault(account => account.ProfileId == id) : null;
        if (selected is not null)
        {
            _selectedAccount = selected;
            Raise(nameof(SelectedAccount));
        }

        HasSessions = _accounts.Count > 0;
        HasResults = visibleAccounts.Count > 0;
        EmptyText = !HasSessions ? text[_snapshot is null ? "rm.empty.measuring" : "rm.empty.none"]
            : HasResults ? string.Empty : text.Format("rm.empty.search", query);
    }

    // Values are compared at display precision (MiB, 0.1 %), so sub-display jitter never reorders rows; ties fall back
    // to the name and then the stable ID. Unavailable values always sort last, in either direction.
    private Comparison<ResourceAccountItem> AccountComparer(UiText text)
    {
        CompareInfo compare = text.Culture.CompareInfo;
        return (x, y) =>
        {
            int result = SortKey switch
            {
                ResourceSortKey.Ram => CompareValues(Mib(x.Ram), Mib(y.Ram)),
                ResourceSortKey.Commit => CompareValues(Mib(x.Commit), Mib(y.Commit)),
                ResourceSortKey.Cpu => CompareValues(Tenths(x.Cpu), Tenths(y.Cpu)),
                _ => 0
            };
            if (result != 0) return result;
            result = compare.Compare(x.Name, y.Name, CompareOptions.IgnoreCase);
            if (SortKey == ResourceSortKey.Name && SortDescending) result = -result;
            if (result != 0) return result;
            result = compare.Compare(x.GameName, y.GameName, CompareOptions.IgnoreCase);
            return result != 0 ? result : string.CompareOrdinal(x.ProfileId, y.ProfileId);
        };
    }

    private Comparison<ResourceGameItem> GameComparer(UiText text)
    {
        CompareInfo compare = text.Culture.CompareInfo;
        return (x, y) =>
        {
            int result = SortKey switch
            {
                ResourceSortKey.Ram => CompareValues(Mib(x.Ram), Mib(y.Ram)),
                ResourceSortKey.Commit => CompareValues(Mib(x.Commit), Mib(y.Commit)),
                ResourceSortKey.Cpu => CompareValues(Tenths(x.Cpu), Tenths(y.Cpu)),
                _ => 0
            };
            if (result != 0) return result;
            result = compare.Compare(x.Name, y.Name, CompareOptions.IgnoreCase);
            if (SortKey == ResourceSortKey.Name && SortDescending) result = -result;
            return result != 0 ? result : string.CompareOrdinal(x.GameId, y.GameId);
        };
    }

    private int CompareValues(long? x, long? y)
    {
        if (x is null || y is null) return x is null == y is null ? 0 : x is null ? 1 : -1;
        int result = x.Value.CompareTo(y.Value);
        return SortDescending ? -result : result;
    }

    private static long? Mib(long? bytes) => bytes is long value ? value >> 20 : null;
    private static long? Tenths(double? percent) => percent is double value ? (long)Math.Round(value * 10) : null;

    /// <summary>Makes <paramref name="target"/> equal to <paramref name="desired"/> with the fewest removals, moves and
    /// inserts. Items are matched by reference (they are keyed and reused), so nothing is recreated.</summary>
    internal static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> desired) where T : class
    {
        var keep = new HashSet<T>(desired, ReferenceEqualityComparer.Instance);
        for (int i = target.Count - 1; i >= 0; i--)
            if (!keep.Contains(target[i])) target.RemoveAt(i);
        for (int i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], desired[i])) continue;
            int existing = -1;
            for (int j = i + 1; j < target.Count; j++)
                if (ReferenceEquals(target[j], desired[i])) { existing = j; break; }
            if (existing >= 0) target.Move(existing, i);
            else target.Insert(i, desired[i]);
        }
    }

    private string SortLabel(UiText text)
    {
        string Header(ResourceSortKey key, string column) =>
            text[column] + (SortKey == key ? SortDescending ? " ▼" : " ▲" : string.Empty);
        NameHeader = Header(ResourceSortKey.Name, "rm.col.name");
        RamHeader = Header(ResourceSortKey.Ram, "rm.col.ram");
        CommitHeader = Header(ResourceSortKey.Commit, "rm.col.commit");
        CpuHeader = Header(ResourceSortKey.Cpu, "rm.col.cpu");
        return text.Format("rm.sort.current", text[$"rm.sort.{SortKey}"], text[SortDescending ? "rm.sort.descending" : "rm.sort.ascending"]);
    }

    /// <summary>Column headers with the active sort direction (▲ ascending, ▼ descending).</summary>
    public string NameHeader { get => _nameHeader; private set => Set(ref _nameHeader, value); }
    public string RamHeader { get => _ramHeader; private set => Set(ref _ramHeader, value); }
    public string CommitHeader { get => _commitHeader; private set => Set(ref _commitHeader, value); }
    public string CpuHeader { get => _cpuHeader; private set => Set(ref _cpuHeader, value); }
    private string _nameHeader = string.Empty, _ramHeader = string.Empty, _commitHeader = string.Empty, _cpuHeader = string.Empty;

    // ------------------------------------------------------------------ diagnostics

    private void RenderDiagnostics(UiText text)
    {
        AttributedResourceSnapshot? a = Attributed;
        CultureInfo culture = text.Culture;
        ResourceUsage? app = a?.Application;
        MeasuredProcessesText = app is null ? "—" : app.Processes == 1 ? text["res.processes.one"] : text.Format("res.processes", app.Processes);
        RamCoverageText = app is null ? "—" : CoverageLine(app.PrivateWorkingSet.Quality, app.PrivateWorkingSet.Measured, app.PrivateWorkingSet.Observed, text);
        CommitCoverageText = app is null ? "—" : CoverageLine(app.PrivateCommit.Quality, app.PrivateCommit.Measured, app.PrivateCommit.Observed, text);
        CpuCoverageText = app is null ? "—" : a!.CpuInterval is null ? text["res.cpuWaiting"]
            : CoverageLine(app.CpuPercentOfMachine.Quality, app.CpuPercentOfMachine.Measured, app.CpuPercentOfMachine.Observed, text);
        DiscoveryText = a is null ? "—" : !a.Coverage.DiscoverySucceeded ? text["rm.discovery.failed"]
            : text.Format("rm.discovery", a.Coverage.EnvironmentsEnumerated, a.Coverage.Environments, a.Coverage.EnvironmentsEmpty,
                a.Coverage.EnvironmentsFailed, a.Coverage.RunningSessionsWithoutEnvironment);

        var breakdown = new List<ResourceBreakdownItem>();
        if (a is not null)
        {
            breakdown.Add(BreakdownRow("host", text["rm.diag.host"], text["rm.diag.host.detail"], a.Host, a, text, culture));
            breakdown.Add(BreakdownRow("browser", text["rm.diag.browser"], text["rm.diag.browser.detail"], a.Browser, a, text, culture));
            breakdown.Add(BreakdownRow("shared", text["rm.diag.shared"], text["rm.diag.shared.detail"], a.Shared, a, text, culture));
            breakdown.Add(BreakdownRow("unattributed", text["rm.diag.unattributed"], text["rm.diag.unattributed.detail"], a.Unattributed, a, text, culture));
        }
        Sync(Breakdown, breakdown);

        RenderCensus(a, text, culture);
        RenderIncidents(a, text, culture);
        RenderFaults(text, culture);
    }

    private ResourceBreakdownItem BreakdownRow(string key, string label, string detail, ResourceUsage usage,
        AttributedResourceSnapshot snapshot, UiText text, CultureInfo culture, Dictionary<string, ResourceBreakdownItem>? cache = null)
    {
        cache ??= _breakdown;
        if (!cache.TryGetValue(key, out ResourceBreakdownItem? item)) cache[key] = item = new ResourceBreakdownItem(key);
        item.Label = label;
        item.Detail = detail;
        item.RamText = MetricValue(usage.PrivateWorkingSet, culture);
        item.CommitText = MetricValue(usage.PrivateCommit, culture);
        item.CpuText = snapshot.CpuInterval is null ? "…" : usage.CpuPercentOfMachine.Value is double cpu ? Percent(cpu, culture) : "—";
        item.ProcessesText = usage.Processes == 1 ? text["rm.processes.one"] : text.Format("rm.processes", usage.Processes);
        item.QualityText = usage.Processes == 0 && usage.PrivateWorkingSet.Quality == ResourceQuality.Complete
            ? text["rm.quality.none"] : QualityLine(usage.PrivateWorkingSet.Quality, usage.PrivateWorkingSet.Measured, usage.PrivateWorkingSet.Observed, text);
        return item;
    }

    private void RenderCensus(AttributedResourceSnapshot? a, UiText text, CultureInfo culture)
    {
        ResourceProcessCensus census = a?.Census ?? ResourceProcessCensus.NotConfigured;
        CensusFreshness freshness = a?.CensusFreshness ?? CensusFreshness.NotConfigured;
        CensusFreshness = freshness;
        int age = a?.CensusAge is TimeSpan censusAge ? Math.Max(0, (int)Math.Round(censusAge.TotalSeconds)) : 0;
        CensusStatusText = census.Status switch
        {
            ProcessCensusStatus.NotConfigured => text["rm.census.notConfigured"],
            ProcessCensusStatus.Failed => text.Format(freshness == CensusFreshness.Measured ? "rm.census.failed" : "rm.census.failed.cached", age),
            _ => freshness switch
            {
                CensusFreshness.Measured => text["rm.census.measured"],
                CensusFreshness.Cached => text.Format("rm.census.cached", age),
                CensusFreshness.Invalidated => text.Format("rm.census.invalidated", age),
                _ => text["rm.census.notConfigured"]
            }
        };
        CensusCountsText = census.Status != ProcessCensusStatus.Completed ? string.Empty
            : text.Format("rm.census.counts", census.SdkProcesses, census.SdkProcessesInTree, census.AdditionalRows.Length,
                census.ExcludedAfterDiscovery, census.Unverified);
        CensusUsageText = census.Status != ProcessCensusStatus.Completed || census.AdditionalRows.IsEmpty ? string.Empty
            : census.CpuInterval is TimeSpan window && census.Additional.CpuPercentOfMachine.Value is double cpu
                ? text.Format("rm.census.usage", MetricValue(census.Additional.PrivateWorkingSet, culture), MetricValue(census.Additional.PrivateCommit, culture),
                    Percent(cpu, culture), Math.Round(window.TotalSeconds).ToString(culture))
                : text.Format("rm.census.usage.nocpu", MetricValue(census.Additional.PrivateWorkingSet, culture), MetricValue(census.Additional.PrivateCommit, culture));
        CensusNote = text["rm.census.note"];

        // Helper rows are named after an account only while the census is not invalidated and the row's own environment
        // generation is still that account's: a retired environment's helper is never shown under its replacement.
        var accountByEnvironment = new Dictionary<Guid, ResourceAccountItem>();
        foreach (ResourceAccountItem account in _accounts.Values)
            if (account.EnvironmentId is Guid environment) accountByEnvironment.TryAdd(environment, account);
        var rows = new List<ResourceBreakdownItem>();
        if (census.Status == ProcessCensusStatus.Completed && a is not null)
        {
            foreach (var group in census.AdditionalRows.GroupBy(row => (row.Ownership, row.EnvironmentId)).OrderBy(group => group.Key.Ownership))
            {
                string owner = group.Key switch
                {
                    { Ownership: ResourceOwnership.Account, EnvironmentId: Guid environment }
                        when freshness != CensusFreshness.Invalidated && accountByEnvironment.TryGetValue(environment, out ResourceAccountItem? account)
                        => text.Format("rm.census.owner.account", account.Name, account.GameName),
                    // Invalidated: still not named after an account, but an environment that is still running is not
                    // called retired either.
                    { Ownership: ResourceOwnership.Account, EnvironmentId: Guid environment } when accountByEnvironment.ContainsKey(environment)
                        => text["rm.census.owner.unmatched"],
                    { Ownership: ResourceOwnership.Account } => text["rm.census.owner.retired"],
                    { Ownership: ResourceOwnership.Shared } => text["rm.diag.shared"],
                    { EnvironmentId: null } => text["rm.diag.host"],
                    _ => text["rm.diag.unattributed"]
                };
                string key = $"{group.Key.Ownership}:{group.Key.EnvironmentId:N}";
                ResourceUsage usage = ResourceAttribution.Sum(group, true);
                if (!_censusRows.TryGetValue(key, out ResourceBreakdownItem? item)) _censusRows[key] = item = new ResourceBreakdownItem(key);
                item.Label = owner;
                item.Detail = group.Count() == 1 ? text["rm.census.helper.one"] : text.Format("rm.census.helper", group.Count());
                item.RamText = MetricValue(usage.PrivateWorkingSet, culture);
                item.CommitText = MetricValue(usage.PrivateCommit, culture);
                item.CpuText = usage.CpuPercentOfMachine.Value is double helperCpu ? Percent(helperCpu, culture) : "—";
                item.ProcessesText = item.Detail;
                item.QualityText = string.Empty;
                rows.Add(item);
            }
        }
        foreach (string gone in _censusRows.Keys.Where(key => rows.All(row => row.Key != key)).ToArray()) _censusRows.Remove(gone);
        Sync(CensusRows, rows);
    }

    private void RenderIncidents(AttributedResourceSnapshot? a, UiText text, CultureInfo culture)
    {
        var rows = new List<ResourceIncidentItem>();
        foreach (BrowserProcessFailure failure in (a?.RecentFailures ?? []).Reverse())
        {
            string key = failure.Sequence > 0 ? $"#{failure.Sequence}" : $"{failure.At.UtcTicks}:{failure.SessionId:N}:{failure.Kind}";
            if (!_incidents.TryGetValue(key, out ResourceIncidentItem? item)) _incidents[key] = item = new ResourceIncidentItem(key);
            bool current = a!.IsCurrent(failure);
            item.IsCurrent = current;
            item.TimeText = ResourceSummary.IncidentTime(failure.At, culture);
            item.CategoryText = text[$"res.failure.{failure.Category}"];
            item.AccountText = _directory.AccountName(failure.ProfileId) ?? text["rm.account.unknown"];
            item.StateText = failure.RecoveredAt is DateTimeOffset recovered
                ? text.Format("rm.incident.recovered", ResourceSummary.IncidentTime(recovered, culture))
                : text[current ? "rm.incident.current" : a.IsLiveGeneration(failure) ? "rm.incident.diagnostic" : "rm.incident.history"];
            rows.Add(item);
        }
        foreach (string gone in _incidents.Keys.Where(key => rows.All(row => row.Key != key)).ToArray()) _incidents.Remove(gone);
        Sync(Incidents, rows);
        HasIncidents = rows.Count > 0;
        IncidentsEmptyText = rows.Count == 0 ? text["rm.incidents.none"] : string.Empty;
    }

    private void RenderFaults(UiText text, CultureInfo culture)
    {
        var rows = new List<ResourceFaultItem>();
        foreach (ResourceMonitorFault fault in _feed?.Faults ?? [])
        {
            string key = $"{fault.Source}:{fault.Handler}:{fault.ExceptionType}";
            if (!_faults.TryGetValue(key, out ResourceFaultItem? item)) _faults[key] = item = new ResourceFaultItem(key);
            item.Text = text.Format("rm.fault", text[$"rm.fault.{fault.Source}"], fault.ExceptionType, fault.Occurrences);
            item.Detail = text.Format("rm.fault.detail", fault.Handler, ResourceSummary.IncidentTime(fault.FirstAt, culture),
                ResourceSummary.IncidentTime(fault.LastAt, culture));
            rows.Add(item);
        }
        foreach (string gone in _faults.Keys.Where(key => rows.All(row => row.Key != key)).ToArray()) _faults.Remove(gone);
        Sync(Faults, rows);
        HasFaults = rows.Count > 0;
        FaultsText = rows.Count == 0 ? text["rm.faults.none"] : string.Empty;
    }

    // ------------------------------------------------------------------ freshness and status

    private void UpdateFreshness(UiText text)
    {
        DateTimeOffset now = _clock();
        AttributedResourceSnapshot? a = Attributed;
        if (_snapshot is null)
        {
            IsStale = false;
            State = _attached && _feed is null ? ResourceDisplayState.Unavailable : ResourceDisplayState.Measuring;
            StatusText = text[State == ResourceDisplayState.Unavailable ? "res.unavailable" : "res.measuring"];
            FreshnessText = State == ResourceDisplayState.Unavailable ? text["res.unavailable.detail"] : text["rm.fresh.waiting"];
            return;
        }
        TimeSpan age = now - _snapshot.At;
        bool future = age < -FutureTolerance;
        IsStale = future || age > StaleAfter;
        int seconds = Math.Max(0, (int)Math.Round(age.TotalSeconds));
        FreshnessText = future ? text["rm.fresh.future"]
            : IsStale ? text.Format("res.stale.detail", seconds)
            : seconds <= 1 ? text["rm.fresh.now"] : text.Format("rm.fresh.ago", seconds);
        bool cpuGap = a is { CpuInterval: not null } && a.Application.CpuPercentOfMachine.Quality != ResourceQuality.Complete;
        State = a is null ? ResourceDisplayState.Unavailable
            : IsStale ? ResourceDisplayState.Stale
            : _snapshot.Status == SampleStatus.Partial || cpuGap ? ResourceDisplayState.Partial
            : ResourceDisplayState.Live;
        StatusText = State switch
        {
            ResourceDisplayState.Live => text["res.live"],
            ResourceDisplayState.Partial => text["res.partial"],
            ResourceDisplayState.Stale => text["res.stale"],
            ResourceDisplayState.Unavailable => text["res.unavailable"],
            _ => text["res.measuring"]
        };
    }

    // ------------------------------------------------------------------ formatting

    /// <summary>Binary units: MiB below 1 GiB (one decimal below 10 MiB), GiB with two decimals above.</summary>
    public static string BinaryBytes(long bytes, IFormatProvider culture)
    {
        double mib = bytes / (double)(1L << 20);
        if (bytes >= 1L << 30) return string.Format(culture, "{0:0.00} GiB", bytes / (double)(1L << 30));
        return mib < 10 ? string.Format(culture, "{0:0.0} MiB", mib) : string.Format(culture, "{0:0} MiB", mib);
    }

    public static string Percent(double value, IFormatProvider culture) => string.Format(culture, "{0:0.0} %", value);

    /// <summary>A measured value (partial values keep their number); "—" when nothing was measured, never 0.</summary>
    internal static string MetricValue(ResourceMetric<long>? metric, IFormatProvider culture) =>
        metric?.Value is long bytes ? BinaryBytes(bytes, culture) : "—";

    internal static string QualityLabel(ResourceQuality quality, UiText text) => text[$"rm.quality.{quality}"];

    /// <summary>"Complete", "Partial · 4 of 5 processes measured" or "Unavailable".</summary>
    internal static string QualityLine(ResourceQuality quality, int measured, int observed, UiText text) => quality switch
    {
        ResourceQuality.Complete => text["rm.quality.Complete"],
        ResourceQuality.Partial => text.Format("res.cpu.partial", measured, observed),
        _ => text["rm.quality.Unavailable"]
    };

    private static string CoverageLine(ResourceQuality quality, int measured, int observed, UiText text) => quality switch
    {
        ResourceQuality.Complete => observed == 1 ? text["rm.coverage.all.one"] : text.Format("rm.coverage.all", observed),
        ResourceQuality.Partial => text.Format("res.cpu.partial", measured, observed),
        _ => text["rm.quality.Unavailable"]
    };

    private static (string Value, string Detail, ResourceQuality? Quality) CpuPresentation(AttributedResourceSnapshot? snapshot,
        ResourceMetric<double>? metric, UiText text, bool overall)
    {
        if (snapshot is null || metric is null) return ("—", string.Empty, null);
        CultureInfo culture = text.Culture;
        // CPU needs two samples: before the second one its absence is expected, not a coverage gap.
        if (snapshot.CpuInterval is null) return ("—", text["res.cpuWaiting"], null);
        ResourceMetric<double> cpu = metric.Value;
        string value = cpu.Value is double percent ? Percent(percent, culture) : "—";
        string detail = cpu.Quality switch
        {
            ResourceQuality.Complete => overall ? text.Format("res.ofMachine", snapshot.LogicalProcessors) : text["rm.quality.Complete"],
            ResourceQuality.Partial => text.Format("res.cpu.partial", cpu.Measured, cpu.Observed),
            _ => text["rm.quality.Unavailable"]
        };
        return (value, detail, cpu.Quality);
    }

    private static string LifecycleLabel(SessionState state, SessionPresence presence, UiText text) => state switch
    {
        SessionState.Starting => text["state.Starting"],
        SessionState.Running => text[presence == SessionPresence.Visible ? "state.Running" : "state.Background"],
        SessionState.Stopping => text["state.Stopping"],
        SessionState.Faulted => text["rm.lifecycle.faulted"],
        SessionState.Failed => text["state.Failed"],
        _ => text["state.Stopped"]
    };

    // ------------------------------------------------------------------ backing fields

    private ResourceDisplayState _state = ResourceDisplayState.Measuring;
    private string _statusText = string.Empty, _freshnessText = string.Empty, _ramText = "—", _ramDetail = string.Empty,
        _commitText = "—", _commitDetail = string.Empty, _cpuText = "—", _cpuDetail = string.Empty, _sessionsText = string.Empty,
        _capacityText = string.Empty, _coverageText = string.Empty, _scopeText = string.Empty, _incidentSummary = string.Empty,
        _ramTrendText = string.Empty, _cpuTrendText = string.Empty, _totalRamText = "—", _availableRamText = "—",
        _usedRamText = "—", _systemCommitText = "—", _commitLimitText = "—", _pressureText = string.Empty,
        _pressureDetail = string.Empty, _searchText = string.Empty, _sortText = string.Empty, _emptyText = string.Empty,
        _notRunningText = string.Empty, _measuredProcessesText = "—", _ramCoverageText = "—", _commitCoverageText = "—",
        _cpuCoverageText = "—", _discoveryText = "—", _censusStatusText = string.Empty, _censusCountsText = string.Empty,
        _censusUsageText = string.Empty, _censusNote = string.Empty, _faultsText = string.Empty;
    private bool _isStale, _hasUsedRamBar, _hasSystemCommitBar, _hasSessions, _hasResults, _hasIncidents, _hasFaults;
    private DateTimeOffset? _measuredAt;
    private ResourceQuality? _ramQuality, _commitQuality, _cpuQuality;
    private int _running, _visible, _background, _sessionLimit;
    private IReadOnlyList<TrendPoint> _ramTrend = [], _cpuTrend = [];
    private string _ramTrendScaleText = "64 MiB";
    private double _ramTrendMaximum = 64, _cpuTrendMaximum = 5, _usedRamFraction, _systemCommitFraction;
    private ResourcePressureState _pressure;
    private ResourceSortKey _sortKey = ResourceSortKey.Ram;
    private bool _sortDescending = true;
    private ResourceAccountItem? _selectedAccount;
    private CensusFreshness _censusFreshness;
}

/// <summary>Resolves names and capacity from the sidebar's library model (already kept for every saved account).</summary>
public sealed class SidebarResourceDirectory(SidebarModel model) : IResourceDirectory
{
    public string? AccountName(string profileId) => model.FindAccountRow(profileId)?.Name;

    public ResourceGameIdentity? Game(string gameId) =>
        model.GameRows.FirstOrDefault(row => row.GameId == gameId) is SidebarGameRow row
            ? new ResourceGameIdentity(row.Name, row.Initials, row.ColorIndex) : null;

    public int SessionLimit => model.Limit;
    public int SavedAccounts => model.GameRows.Sum(row => row.ProfileCount);
}
