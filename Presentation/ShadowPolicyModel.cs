using System.Collections.ObjectModel;
using System.Globalization;
using PokeQuad.Resources.Policy;
using PokeQuad.Sessions;

namespace PokeQuad.Presentation;

/// <summary>One simulated mode in the shadow-policy section. Keyed by its position; the same object is reused.</summary>
public sealed class ShadowLaneItem(int index) : ResourceItemBase
{
    public int Index { get; } = index;
    public string ModeText { get => _mode; internal set => Set(ref _mode, value); }
    public string BadgeText { get => _badge; internal set => Set(ref _badge, value); }
    public bool IsConfigured { get => _configured; internal set => Set(ref _configured, value); }
    public string EligibleText { get => _eligible; internal set => Set(ref _eligible, value); }
    public string LowText { get => _low; internal set => Set(ref _low, value); }
    public string RestoresText { get => _restores; internal set => Set(ref _restores, value); }
    public string StateText { get => _state; internal set => Set(ref _state, value); }
    public string LastText { get => _last; internal set => Set(ref _last, value); }
    private string _mode = string.Empty, _badge = string.Empty, _eligible = string.Empty, _low = string.Empty,
        _restores = string.Empty, _state = string.Empty, _last = string.Empty;
    private bool _configured;
}

/// <summary>One running session's simulated decisions. Keyed by session generation; the same object is reused.</summary>
public sealed class ShadowSessionItem(Guid sessionId) : ResourceItemBase
{
    public Guid SessionId { get; } = sessionId;
    public string Name { get => _name; internal set => Set(ref _name, value); }
    public string PresenceText { get => _presence; internal set => Set(ref _presence, value); }
    public string BalancedText { get => _balanced; internal set => Set(ref _balanced, value); }
    public string ConservativeText { get => _conservative; internal set => Set(ref _conservative, value); }
    public bool BalancedLow { get => _balancedLow; internal set => Set(ref _balancedLow, value); }
    public bool ConservativeLow { get => _conservativeLow; internal set => Set(ref _conservativeLow, value); }
    private string _name = string.Empty, _presence = string.Empty, _balanced = string.Empty, _conservative = string.Empty;
    private bool _balancedLow, _conservativeLow;
}

/// <summary>One history line: run time, mode, session ordinal and a localized reason. No account, profile or path.</summary>
public sealed record ShadowHistoryItem(string TimeText, string ModeText, string SessionText, string ReasonText);

/// <summary>
/// Phase 5E.2: one session of the experimental actual lane: requested (desired) target, pending command, target confirmed
/// by readback, failure, unresolved restoration, generation, policy reason and the latest transition latency. Filled only
/// in the experimental build with an armed adapter; the production build never shows it.
/// </summary>
public sealed record ShadowActualItem(string SessionText, string GenerationText, string RequestedText, string PendingText,
    string ConfirmedText, string ReasonText, string FailureText, string LatencyText, bool Unresolved);

/// <summary>
/// Phase 5E.1 read-only presentation of the shadow-mode policy. It subscribes to the service while the Resource Manager
/// is open and only reads the engines' in-memory views. It contains no input and cannot change a mode or a browser.
/// </summary>
public sealed class ShadowPolicyModel : ResourceItemBase
{
    public const int HistoryRows = 12;

    private readonly ResourcePolicyService? _service;
    private readonly IResourceDirectory _directory;
    private readonly Dictionary<Guid, ShadowSessionItem> _sessions = [];
    private bool _attached;

    public ShadowPolicyModel(ResourcePolicyService? service, IResourceDirectory directory)
    {
        _service = service;
        _directory = directory;
        for (int index = 0; index < ResourcePolicyService.SimulatedModes.Length; index++) Lanes.Add(new ShadowLaneItem(index));
        Render();
    }

    public bool IsAvailable => _service is { IsDisposed: false };
    public bool IsAttached => _attached;
    public ObservableCollection<ShadowLaneItem> Lanes { get; } = [];
    public ObservableCollection<ShadowSessionItem> Sessions { get; } = [];
    public ObservableCollection<ShadowHistoryItem> History { get; } = [];
    /// <summary>Phase 5E.2 experimental actual lane (empty unless an isolated probe armed the adapter).</summary>
    public ObservableCollection<ShadowActualItem> ActualRows { get; } = [];
    public ObservableCollection<string> ActualTransitions { get; } = [];
    public string ActualTitle { get => _actualTitle; private set => Set(ref _actualTitle, value); }
    public string ActualStatus { get => _actualStatus; private set => Set(ref _actualStatus, value); }
    private string _actualTitle = string.Empty, _actualStatus = string.Empty;
    public string UnavailableText { get => _unavailable; private set => Set(ref _unavailable, value); }
    public string ConfigText { get => _config; private set => Set(ref _config, value); }
    public string PressureText { get => _pressure; private set => Set(ref _pressure, value); }
    public string EpisodeText { get => _episode; private set => Set(ref _episode, value); }
    public string CommitText { get => _commit; private set => Set(ref _commit, value); }
    public string SessionsEmptyText { get => _sessionsEmpty; private set => Set(ref _sessionsEmpty, value); }
    public string HistoryEmptyText { get => _historyEmpty; private set => Set(ref _historyEmpty, value); }
    public string OverheadText { get => _overhead; private set => Set(ref _overhead, value); }
    public string BalancedHeader { get => _balancedHeader; private set => Set(ref _balancedHeader, value); }
    public string ConservativeHeader { get => _conservativeHeader; private set => Set(ref _conservativeHeader, value); }
    private string _unavailable = string.Empty, _config = string.Empty, _pressure = string.Empty, _episode = string.Empty,
        _commit = string.Empty, _sessionsEmpty = string.Empty, _historyEmpty = string.Empty, _overhead = string.Empty,
        _balancedHeader = string.Empty, _conservativeHeader = string.Empty;

    /// <summary>
    /// Subscribes to the policy service. <paramref name="followLanguage"/> is false when an owner (the Resource Manager)
    /// already follows language changes and calls <see cref="Render"/>, so a window holds one language subscription.
    /// </summary>
    public void Attach(bool followLanguage = true)
    {
        if (_attached) return;
        _attached = true;
        _followLanguage = followLanguage;
        if (followLanguage) UiText.Instance.LanguageChanged += OnLanguageChanged;
        if (_service is not null) _service.Changed += OnChanged;
        Render();
    }

    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        if (_followLanguage) UiText.Instance.LanguageChanged -= OnLanguageChanged;
        _followLanguage = false;
        if (_service is not null) _service.Changed -= OnChanged;
    }

    private bool _followLanguage;

    private void OnChanged(object? sender, EventArgs e) => Render();
    private void OnLanguageChanged(object? sender, EventArgs e) => Render();

    public void Render()
    {
        UiText text = UiText.Instance;
        CultureInfo culture = text.Culture;
        BalancedHeader = text["rm.balanced"];
        ConservativeHeader = text["rm.conservative"];
        ResourcePolicyParameters parameters = _service?.Parameters ?? ResourcePolicyParameters.Default;
        ConfigText = text.Format("policy.config", Duration(parameters.ConservativeBackgroundDwell, text),
            Duration(parameters.BalancedBackgroundDwell, text), Duration(parameters.PressureSustain, text),
            Duration(parameters.RecoveryHysteresis, text), Duration(parameters.UnknownPressureGrace, text));
        if (!IsAvailable)
        {
            UnavailableText = text["policy.unavailable"];
            PressureText = EpisodeText = CommitText = OverheadText = string.Empty;
            SessionsEmptyText = text["policy.sessions.none"];
            HistoryEmptyText = text["policy.history.empty"];
            foreach (ShadowLaneItem lane in Lanes) RenderLane(lane, null, text);
            Sessions.Clear();
            _sessions.Clear();
            History.Clear();
            return;
        }
        UnavailableText = string.Empty;
        PolicyEngineView[] views = _service!.Lanes.Select(lane => lane.Engine.View()).ToArray();
        for (int index = 0; index < Lanes.Count; index++) RenderLane(Lanes[index], views[index], text);

        PressureView pressure = views[0].Pressure;
        string level = text[$"policy.pressure.{pressure.Level}"];
        TimeSpan? since = pressure.Level switch
        {
            PhysicalPressureLevel.Elevated => pressure.ElevatedFor,
            PhysicalPressureLevel.Normal => pressure.NormalFor,
            PhysicalPressureLevel.Unknown => pressure.UnknownFor,
            _ => null
        };
        PressureText = since is TimeSpan duration ? text.Format("policy.pressure.line", level, Duration(duration, text))
            : text.Format("policy.pressure.line.short", level);
        // The Balanced lane owns the pressure episode; every lane observes the same readings.
        PressureView balanced = views[ResourcePolicyService.SimulatedModes.IndexOf(PolicyMode.Balanced)].Pressure;
        EpisodeText = text[balanced.EpisodeActive ? "policy.pressure.episode" : "policy.pressure.none"];
        CommitText = pressure.CommitWarning ? text["policy.pressure.commit"] : string.Empty;
        OverheadText = text.Format("policy.overhead", _service.Evaluations.ToString("N0", culture),
            _service.MeanEvaluationCost.TotalMilliseconds.ToString("0.000", culture),
            _service.MaxEvaluationCost.TotalMilliseconds.ToString("0.000", culture));

        RenderSessions(views, text);
        RenderHistory(text);
        RenderActual();
    }

    /// <summary>Phase 5E.2: the experimental actual lane. Production builds compile this to "nothing to show".</summary>
    private void RenderActual()
    {
#if DRIFTR_EXPERIMENTAL_CAPACITY || DRIFTR_OWNER_PREVIEW
        if (_service?.LiveLane is ExperimentalPolicyLane live)
        {
            PolicyEngineView view = live.Engine.View();
            Resources.Policy.Experimental.MemoryTargetAdapter adapter = live.Adapter;
            ActualTitle = CapacityText.Get("actual.title");
            ActualStatus = CapacityText.Format("actual.status", CapacityText.Get($"actual.mode.{live.Mode}"),
                CapacityText.Get(adapter.Armed && !live.Disabled ? "actual.armed" : "actual.disarmed"),
                adapter.LowApplied, adapter.NormalApplied, adapter.Refused, adapter.Failures,
                CapacityText.Get(view.LockedOut ? "actual.locked" : view.ApiUnsupported ? "actual.unsupported" : "actual.ok"));
            var latest = new Dictionary<Guid, ActualTransition>();
            foreach (ActualTransition transition in live.Transitions) latest[transition.SessionId] = transition;
            var rows = view.Sessions.Select(session =>
            {
                latest.TryGetValue(session.SessionId, out ActualTransition? last);
                string target(MemoryTarget? value) => value is MemoryTarget known ? CapacityText.Get($"actual.target.{known}") : CapacityText.Get("actual.target.unknown");
                return new ShadowActualItem(
                    CapacityText.Format("actual.session", session.Ordinal),
                    session.SessionId.ToString("N")[..8],
                    target(session.Desired),
                    session.Pending is PolicyCommand pending ? target(pending.Target) : CapacityText.Get("actual.none"),
                    session.ConfirmedBy == TargetConfirmation.Applied ? target(session.Confirmed)
                        : session.ConfirmedBy == TargetConfirmation.Unresolved ? CapacityText.Get("actual.unresolved")
                        : CapacityText.Get("actual.default"),
                    UiText.Instance[$"policy.reason.{session.Reason}"],
                    last is { Outcome: not PolicyOutcome.Applied } ? $"{last.Outcome} · {last.Failure}" : string.Empty,
                    last is null ? string.Empty : CapacityText.Format("actual.latency", last.EventToConfirmedMicroseconds / 1000.0),
                    session.RestoreUnresolved || session.ConfirmedBy == TargetConfirmation.Unresolved);
            }).ToArray();
            if (!ActualRows.SequenceEqual(rows))
            {
                ActualRows.Clear();
                foreach (ShadowActualItem row in rows) ActualRows.Add(row);
            }
            string[] transitions = live.Transitions.Reverse().Take(HistoryRows / 2).Select(transition => CapacityText.Format("actual.transition",
                RunTime(transition.At), transition.SessionOrdinal, CapacityText.Get($"actual.target.{transition.Requested}"),
                UiText.Instance[$"policy.reason.{transition.Reason}"], transition.Outcome, transition.EventToConfirmedMicroseconds / 1000.0)).ToArray();
            if (!ActualTransitions.SequenceEqual(transitions))
            {
                ActualTransitions.Clear();
                foreach (string line in transitions) ActualTransitions.Add(line);
            }
            return;
        }
#endif
        ActualTitle = ActualStatus = string.Empty;
        if (ActualRows.Count > 0) ActualRows.Clear();
        if (ActualTransitions.Count > 0) ActualTransitions.Clear();
    }

    private void RenderLane(ShadowLaneItem item, PolicyEngineView? view, UiText text)
    {
        PolicyMode mode = view?.Mode ?? ResourcePolicyService.SimulatedModes[item.Index];
        item.ModeText = text[$"rm.{mode.ToString().ToLowerInvariant()}"];
        item.IsConfigured = _service is not null && item.Index == 0 && mode == _service.ConfiguredMode;
        item.BadgeText = text[item.IsConfigured ? "policy.configured" : "policy.simulated"];
        if (view is null)
        {
            item.EligibleText = item.LowText = item.RestoresText = item.LastText = string.Empty;
            item.StateText = text["policy.unavailable"];
            return;
        }
        item.EligibleText = view.Eligible == 1 ? text["policy.lane.eligible.one"] : text.Format("policy.lane.eligible", view.Eligible);
        item.LowText = view.ProposedLow == 1 ? text["policy.lane.low.one"] : text.Format("policy.lane.low", view.ProposedLow);
        long restores = view.Counters.NormalCommands;
        item.RestoresText = restores == 1 ? text["policy.lane.restores.one"] : text.Format("policy.lane.restores", restores);
        item.StateText = text[view.LockedOut ? "policy.lane.state.locked" : view.Disabled ? "policy.lane.state.disabled"
            : view.ApiUnsupported ? "policy.lane.state.unsupported" : "policy.lane.state.ok"];
        PolicyDecisionRecord? last = _service!.Lanes[item.Index].Engine.History.LastOrDefault(IsShown);
        item.LastText = last is null ? string.Empty : text.Format("policy.lane.last", text[$"policy.reason.{last.Reason}"]);
    }

    private void RenderSessions(PolicyEngineView[] views, UiText text)
    {
        int balanced = ResourcePolicyService.SimulatedModes.IndexOf(PolicyMode.Balanced);
        int conservative = ResourcePolicyService.SimulatedModes.IndexOf(PolicyMode.Conservative);
        var current = new HashSet<Guid>();
        int position = 0;
        foreach (SessionPolicyView session in views[0].Sessions)
        {
            current.Add(session.SessionId);
            if (!_sessions.TryGetValue(session.SessionId, out ShadowSessionItem? item))
            {
                item = new ShadowSessionItem(session.SessionId);
                _sessions[session.SessionId] = item;
                Sessions.Insert(Math.Min(position, Sessions.Count), item);
            }
            else if (Sessions.IndexOf(item) is int index && index != position && position < Sessions.Count) Sessions.Move(index, position);
            position++;
            item.Name = _directory.AccountName(session.ProfileId) ?? text.Format("policy.session.fallback", session.Ordinal);
            item.PresenceText = session.State != SessionState.Running ? text["policy.presence.notRunning"]
                : session.PoppedOut ? text["policy.presence.popout"]
                : session.Presence == SessionPresence.Visible ? text["policy.presence.visible"]
                : text.Format("policy.presence.background", Duration(session.BackgroundFor ?? TimeSpan.Zero, text));
            (item.BalancedText, item.BalancedLow) = Decision(views[balanced], session.SessionId, text);
            (item.ConservativeText, item.ConservativeLow) = Decision(views[conservative], session.SessionId, text);
        }
        foreach (Guid gone in _sessions.Keys.Where(id => !current.Contains(id)).ToArray())
        {
            Sessions.Remove(_sessions[gone]);
            _sessions.Remove(gone);
        }
        SessionsEmptyText = Sessions.Count == 0 ? text["policy.sessions.none"] : string.Empty;
    }

    private static (string Text, bool Low) Decision(PolicyEngineView view, Guid sessionId, UiText text)
    {
        SessionPolicyView? session = view.Sessions.FirstOrDefault(candidate => candidate.SessionId == sessionId);
        if (session is null) return (string.Empty, false);
        string target = session.Effective is MemoryTarget effective ? text[$"policy.target.{effective}"] : text["policy.target.unresolved"];
        return ($"{target} · {text[$"policy.reason.{session.Reason}"]}", session.Effective == MemoryTarget.Low);
    }

    /// <summary>
    /// Every lane observes the same pressure, so its episode events are identical in all three; they are listed once,
    /// under Balanced, the only mode that acts on them.
    /// </summary>
    private static bool SharedElsewhere(PolicyMode lane, PolicyDecisionRecord record) =>
        lane != PolicyMode.Balanced && record.Reason is PolicyReason.PressureEpisodeStarted or PolicyReason.PressureEpisodeEnded;

    private void RenderHistory(UiText text)
    {
        var rows = _service!.Lanes
            .SelectMany(lane => lane.Engine.History.Where(record => IsShown(record) && !SharedElsewhere(lane.Mode, record)).Select(record => (lane.Mode, Record: record)))
            .OrderByDescending(entry => entry.Record.At).ThenByDescending(entry => entry.Record.Sequence)
            .Take(HistoryRows)
            .Select(entry => new ShadowHistoryItem(RunTime(entry.Record.At),
                text[$"rm.{entry.Mode.ToString().ToLowerInvariant()}"],
                entry.Record.SessionOrdinal == 0 ? text["policy.history.engine"] : text.Format("policy.history.session", entry.Record.SessionOrdinal),
                ReasonLine(entry.Record, text)))
            .ToArray();
        if (!History.SequenceEqual(rows))
        {
            History.Clear();
            foreach (ShadowHistoryItem row in rows) History.Add(row);
        }
        HistoryEmptyText = History.Count == 0 ? text["policy.history.empty"] : string.Empty;
    }

    /// <summary>The simulated acknowledgement of every command repeats the command line; it is not shown.</summary>
    private static bool IsShown(PolicyDecisionRecord record) =>
        !(record.Reason == PolicyReason.CommandRecorded && record.Outcome == PolicyOutcome.Simulated);

    private static string ReasonLine(PolicyDecisionRecord record, UiText text)
    {
        string reason = text[$"policy.reason.{record.Reason}"];
        if (record.Command is MemoryTarget target && record.Outcome is null) return $"→ {text[$"policy.target.{target}"]} · {reason}";
        if (record.Outcome is PolicyOutcome outcome) return $"{reason} · {text[$"policy.outcome.{outcome}"]}";
        return reason;
    }

    private static string RunTime(TimeSpan at) =>
        $"+{(int)at.TotalHours:00}:{at.Minutes:00}:{at.Seconds:00}";

    internal static string Duration(TimeSpan duration, UiText text)
    {
        long seconds = Math.Max(0, (long)Math.Floor(duration.TotalSeconds));
        return seconds < 60 ? text.Format("policy.duration.seconds", seconds)
            : text.Format("policy.duration.minutes", seconds / 60, seconds % 60);
    }
}
