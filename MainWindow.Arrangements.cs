using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using PokeQuad.Config;
using PokeQuad.Controls;
using PokeQuad.Library;
using PokeQuad.Models;
using PokeQuad.Presentation;
using PokeQuad.Services;
using PokeQuad.Sessions;
using PokeQuad.Workspaces;

namespace PokeQuad;

public partial class MainWindow
{
    private ArrangementCatalog _arrangementCatalog = null!;
    private ArrangementActivation<CoreWebView2Environment> _arrangementActivation = null!;
    private StartupRestoration _restoration = null!;
    private readonly CancellationTokenSource _arrangementShutdown = new();
    private Guid? _completedRestoration;
    private bool _legacyStartup;
    private bool _automaticRestorePending;
    private int? _workspaceThreeOmitted;
    private readonly HashSet<BrowserPanel> _backgroundStarts = [];
    private DispatcherTimer? _arrangementCheckpoint;
    private SessionArrangement? _lastCheckpoint;
    private bool _checkpointWarningShown;
    private Func<string>? _renderArrangementNotice;
    internal ArrangementCatalog Arrangements => _arrangementCatalog;
    internal RestorationState StartupSettings => _restoration.State;
    internal ArrangementActivation<CoreWebView2Environment> ArrangementCommands => _arrangementActivation;

    private void InitializeArrangements()
    {
        _arrangementCatalog = new(AppConfig.AppDataDirectory);
        _restoration = new(_arrangementCatalog);
        _arrangementActivation = new(_workspace, _library);
        _arrangementActivation.Changed += (_, _) => QueueArrangementCheckpoint();
        _arrangementCheckpoint = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _arrangementCheckpoint.Tick += (_, _) => CheckpointArrangement();
        Sidebar.ArrangementsView.Requested += async (_, request) => await ExecuteArrangementRequestAsync(request);
        RefreshArrangementCatalog();
    }

    private void StartConfiguredSessions()
    {
        try
        {
            StartupRequest request = _restoration.Load();
            _legacyStartup = request.Disposition == StartupDisposition.Legacy;
            if (_legacyStartup)
            {
                StartLegacyAccounts();
                return;
            }
            if (request.Disposition == StartupDisposition.Empty) return;
            _automaticRestorePending = request.Disposition == StartupDisposition.Activate;
            Dispatcher.BeginInvoke(async () =>
            {
                if (_shutdownStarted) return;
                try
                {
                    if (request.Disposition == StartupDisposition.Activate)
                    {
                        if (!_automaticRestorePending) return;
                        ActivationResult result = await RestoreAsync(request.Arrangement!);
                        if (!result.Cancelled) ReportArrangementNotice(() => DescribeResult(result));
                    }
                    else
                    {
                        ReportArrangementNotice(() => UiText.Instance[request.Disposition switch
                        {
                            StartupDisposition.ManualRetry => "arr.startup.paused",
                            StartupDisposition.MissingTarget => "arr.startup.missing",
                            _ => "arr.startup.unreadable"
                        }]);
                    }
                }
                catch (Exception error) when (IsArrangementError(error))
                {
                    ReportArrangementNotice(() => DescribeArrangementError(error));
                }
                finally
                {
                    _automaticRestorePending = false;
                    if (_completedRestoration is not null) QueueArrangementCheckpoint();
                }
            }, DispatcherPriority.ContextIdle);
        }
        catch (Exception error) when (IsArrangementError(error))
        {
            Dispatcher.BeginInvoke(() => ReportArrangementNotice(() => DescribeArrangementError(error)), DispatcherPriority.ContextIdle);
        }
    }

    internal SessionArrangement CaptureArrangement()
    {
        int? omitted = _layout == LayoutMode.Three
            ? Enumerable.Range(1, LegacyPositionCount).Except(_shownAccounts).Select(position => (int?)position).FirstOrDefault()
            : null;
        ArrangementGrid? grid = null;
        CaptureSessionGrid(ref grid);
        return _arrangementActivation.Capture(_layout, _selectedAccount, _duoAccount1, _duoAccount2,
            _duoOrientation, _threeLayout, _threeLargeAccount, omitted, grid);
    }

    internal Task<ActivationResult> ApplyArrangementAsync(SessionArrangement arrangement, ActivationPlan? approved = null) =>
        _arrangementActivation.ActivateAsync(arrangement, _arrangementShutdown.Token, approved,
            beforePlacement: () =>
            {
                foreach (int position in _detachedWindows.Keys.ToArray()) DockAccount(position, applyLayout: false);
                UpdateDetachedControls();
            }, applyLayout: ApplyArrangementLayout);

    private void ApplyArrangementLayout(SessionArrangement arrangement)
    {
        bool gridApplied = false;
        ApplyArrangementGrid(arrangement, ref gridApplied);
        if (gridApplied) return;
        _selectedAccount = Math.Clamp(arrangement.SelectedPosition, 1, _maxSessions);
        _duoAccount1 = arrangement.DuoFirst;
        _duoAccount2 = arrangement.DuoSecond;
        _duoOrientation = arrangement.DuoOrientation;
        _threeLayout = arrangement.ThreeLayout;
        _threeLargeAccount = arrangement.ThreeLargePosition;
        if (arrangement.Layout == LayoutMode.Three && _maxSessions >= 4)
        {
            int omitted = arrangement.ThreeOmittedPosition ?? Enumerable.Range(1, LegacyPositionCount)
                .Last(position => position != _selectedAccount && position != _threeLargeAccount);
            _workspaceThreeOmitted = omitted;
            ShowThree();
        }
        else
            ApplyLayout(EntitlementPolicy.EnforceLayout(arrangement.Layout, _maxSessions));
        UpdateDuoOrientationButton();
        UpdateThreeLayoutButton();
        UpdateHeaderButtons();
        QueueRefresh();
    }

    private SessionArrangement? GetRetryTarget()
    {
        try { return _completedRestoration is null ? _restoration.GetRequest().Arrangement : null; }
        catch (Exception error) when (IsArrangementError(error)) { return null; }
    }

    internal void ConfigureStartup(StartupMode mode, string? workspaceId)
    {
        _restoration.Configure(mode, workspaceId);
        _automaticRestorePending = false;
        _legacyStartup = mode == StartupMode.Legacy;
        _completedRestoration = null;
    }

    internal async Task<ActivationResult> RestoreAsync(SessionArrangement target, ActivationPlan? approved = null)
    {
        if (_arrangementActivation.IsActivating || _shutdownStarted)
            return new(_arrangementActivation.Plan(target), 0, [new(ActivationIssue.Busy)]);
        Guid attempt = _restoration.Begin(target);
        ActivationResult result = await ApplyArrangementAsync(target, approved);
        // Keep the durable marker until clean close, even after successful initialization.
        if (result.Succeeded && !_shutdownStarted) _completedRestoration = attempt;
        return result;
    }

    private void QueueArrangementCheckpoint()
    {
        if (IsLoaded && !_shutdownStarted && !_automaticRestorePending && _arrangementCheckpoint?.IsEnabled == false)
            _arrangementCheckpoint.Start();
    }

    private void CheckpointArrangement()
    {
        _arrangementCheckpoint?.Stop();
        if (_shutdownStarted || _automaticRestorePending || _arrangementActivation.IsActivating ||
            _sessionServices.Sessions.Counts() is { Starting: > 0 } or { Stopping: > 0 }) return;
        SessionArrangement arrangement = CaptureArrangement();
        if (_lastCheckpoint is { } previous && (arrangement with { Sessions = previous.Sessions }) == previous &&
            arrangement.Sessions.SequenceEqual(previous.Sessions)) return;
        if (_lastCheckpoint is null && arrangement.Sessions.Count == 0) return;
        try
        {
            _restoration.Checkpoint(arrangement, _completedRestoration);
            _lastCheckpoint = arrangement;
        }
        catch (Exception error) when (IsArrangementError(error))
        {
            if (!_checkpointWarningShown)
            {
                _checkpointWarningShown = true;
                ReportArrangementNotice(() => DescribeArrangementError(error));
            }
        }
    }

    private void SaveArrangementOnClose()
    {
        _arrangementCheckpoint?.Stop();
        _arrangementShutdown.Cancel();
        if (_arrangementActivation.IsActivating || _automaticRestorePending) return;
        try
        {
            SessionArrangement current = CaptureArrangement();
            if (_completedRestoration is Guid attempt)
                _restoration.Finish(attempt, current);
            else
                _restoration.Checkpoint(current);
        }
        catch (Exception error) when (IsArrangementError(error))
        {
            ReportArrangementNotice(() => DescribeArrangementError(error), closing: true);
        }
    }

    internal async Task OpenFavoriteAsync(Favorite favorite)
    {
        if (favorite.Kind == FavoriteKind.Game)
        {
            if (_library.FindGame(favorite.Id) is null) return;
            _sidebarModel.SetExpanded(favorite.Id, true);
            if (_isFullscreen) ToggleFullscreen();
            SetSidebarMode(SidebarMode.Expanded);
            RememberCollapsedGames();
            RefreshSidebar();
            Sidebar.ScrollToGame(favorite.Id);
            return;
        }
        if (_library.FindProfile(favorite.Id) is null) return;
        if (_sessionServices.Sessions.GetStatus(favorite.Id) == ProfileSessionStatus.Running)
        {
            if (_workspace.PositionOf(favorite.Id) is int existing && existing > _maxSessions)
                ShowProfileInPosition(favorite.Id, Math.Clamp(_selectedAccount, 1, _maxSessions));
            else
                SelectProfile(favorite.Id);
            return;
        }

        SessionStartDecision decision = _sessionServices.Sessions.CanStart(favorite.Id);
        if (decision != SessionStartDecision.Started)
        {
            var issue = decision switch
            {
                SessionStartDecision.ProfileNotEntitled => ActivationIssue.Locked,
                SessionStartDecision.LimitReached => ActivationIssue.Capacity,
                SessionStartDecision.ShuttingDown => ActivationIssue.Shutdown,
                _ => ActivationIssue.Busy
            };
            ReportArrangementNotice(() => ArrangementText.Current.Problem(issue));
            return;
        }
        int? position = PositionForNewStart();
        SessionOperationResult result = await _workspace.StartAsync(favorite.Id, position, background: position is null);
        if (result.Succeeded) SelectProfile(favorite.Id);
        else if (!_shutdownStarted)
            ReportArrangementNotice(() => ArrangementText.Current.Problem(result.Decision == SessionStartDecision.LimitReached
                ? ActivationIssue.Capacity : ActivationIssue.Failed));
    }

    internal string DescribePlan(ActivationPlan plan)
    {
        return string.Join("\n", new[]
        {
            UiText.Instance.Format("arr.capacity", plan.RequiredCapacity, plan.Limit),
            DescribeAccounts(UiText.Instance["arr.reuse"], plan.Reuse.Select(item => item.ProfileId)),
            DescribeAccounts(UiText.Instance["arr.start"], plan.Start.Select(item => item.ProfileId)),
            DescribeAccounts(UiText.Instance["arr.outside"], plan.Outside),
            DescribeProblems(plan.Problems)
        }.Where(line => line.Length > 0));
    }

    internal string DescribeResult(ActivationResult result)
    {
        if (result.Stale) return UiText.Instance["arr.stale"];
        return UiText.Instance.Format("arr.result", result.Applied) + "\n" +
            DescribeProblems(result.Problems);
    }

    private string DescribeAccounts(string label, IEnumerable<string> ids) =>
        $"{label}: {string.Join(", ", ids.Select(ArrangementAccountName).DefaultIfEmpty("—"))}";

    private string ArrangementAccountName(string id) =>
        _library.FindProfile(id)?.DisplayName ?? _sessionServices.Profiles.Find(id)?.DisplayName ?? id;

    private string DescribeProblems(IEnumerable<ActivationProblem> problems) => string.Join("\n", problems.Select(problem =>
        ArrangementText.Current.Problem(problem.Issue) +
        (problem.ProfileId is string id ? $" ({ArrangementAccountName(id)})" : "")));

    internal static bool IsArrangementError(Exception error) =>
        error is IOException or UnauthorizedAccessException or LibraryException or ArgumentException or InvalidOperationException;

    internal string DescribeArrangementError(Exception error)
    {
        return UiText.Instance[error switch
        {
            ArrangementConflictException => "arr.conflict",
            ArrangementReadOnlyException => "arr.readonly",
            LibraryException { Code: LibraryErrorCode.InvalidName } => "arr.invalidName",
            _ => "arr.ioError"
        }];
    }

    private void ReportArrangementNotice(Func<string> render, bool closing = false)
    {
        if (_shutdownStarted && !closing) return;
        _renderArrangementNotice = render;
        RefreshArrangementNotice();
        if (closing && !IsRuntimeProbe)
            new WorkspaceReviewDialog(this, UiText.Instance["arr.title"], render()).ShowDialog();
    }

    private void RefreshArrangementNotice() =>
        Sidebar.ArrangementsView.SetNotice(_renderArrangementNotice?.Invoke() ?? "");
}
