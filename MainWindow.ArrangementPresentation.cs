using System.Windows;
using PokeQuad.Controls;
using PokeQuad.Library;
using PokeQuad.Presentation;
using PokeQuad.Workspaces;

namespace PokeQuad;

public partial class MainWindow
{
    private IReadOnlyList<Favorite> _savedFavorites = [];
    private IReadOnlyList<SavedWorkspace> _savedWorkspaces = [];

    private void RefreshArrangementCatalog()
    {
        try
        {
            var favorites = Arrangements.Favorites;
            var workspaces = Arrangements.Workspaces;
            _savedFavorites = favorites.Value.Items;
            _savedWorkspaces = workspaces.Value.Items;
            RefreshArrangementProjection();
            if (favorites.Status is ArrangementReadStatus.Recovered or ArrangementReadStatus.Future or ArrangementReadStatus.Damaged ||
                workspaces.Status is ArrangementReadStatus.Recovered or ArrangementReadStatus.Future or ArrangementReadStatus.Damaged)
                ReportArrangementNotice(() =>
                {
                    var text = ArrangementText.Current;
                    return string.Join("\n", new[] { text.ReadNotice(favorites.Status), text.ReadNotice(workspaces.Status) }
                        .Where(notice => notice.Length > 0).Distinct());
                });
        }
        catch (Exception error) when (IsArrangementError(error))
        {
            ReportArrangementNotice(() => DescribeArrangementError(error));
        }
    }

    private void RefreshArrangementProjection()
    {
        FavoriteDisplay[] rows = _savedFavorites.Select(favorite =>
        {
            SidebarRow? row = favorite.Kind == FavoriteKind.Profile
                ? _sidebarModel.FindAccountRow(favorite.Id)
                : _sidebarModel.GameRows.FirstOrDefault(game => game.GameId == favorite.Id);
            string name = row switch
            {
                SidebarAccountRow account => account.Name,
                SidebarGameRow game => game.Name,
                _ => UiText.Instance["arr.missing"]
            };
            return new FavoriteDisplay(favorite, row, name);
        }).ToArray();
        Sidebar.ArrangementsView.Update(rows, _savedWorkspaces);
    }

    private void AddPremiumFavorite(Favorite favorite)
    {
        try
        {
            Arrangements.AddFavorite(favorite);
            RefreshArrangementCatalog();
        }
        catch (Exception error) when (IsArrangementError(error))
        {
            ReportArrangementNotice(() => DescribeArrangementError(error));
        }
    }

    internal async Task ExecuteArrangementRequestAsync(ArrangementRequest request)
    {
        if (_shutdownStarted || _repairInProgress || _restartInProgress || ArrangementCommands.IsActivating) return;
        var text = UiText.Instance;
        var view = Sidebar.ArrangementsView;
        view.SetBusy(true);
        try
        {
            switch (request.Action)
            {
                case ArrangementAction.OpenFavorite when request.Favorite is { } favorite:
                    await OpenFavoriteAsync(favorite);
                    break;
                case ArrangementAction.RemoveFavorite when request.Favorite is { } favorite:
                    Arrangements.RemoveFavorite(favorite);
                    break;
                case ArrangementAction.FavoriteUp or ArrangementAction.FavoriteDown when request.Favorite is { } favorite:
                    Arrangements.MoveFavorite(favorite, request.Action == ArrangementAction.FavoriteUp ? -1 : 1);
                    break;
                case ArrangementAction.Save:
                    if (AskWorkspaceName("") is string name) Arrangements.Create(name, CaptureArrangement());
                    break;
                case ArrangementAction.Open when request.Workspace is { } item:
                    await ReviewWorkspaceAsync(this, item.Arrangement, retry: false);
                    break;
                case ArrangementAction.Rename when request.Workspace is { } item:
                    if (AskWorkspaceName(item.Name) is string newName) Arrangements.Rename(item, newName);
                    break;
                case ArrangementAction.Update when request.Workspace is { } item:
                    if (new WorkspaceReviewDialog(this, item.Name, text["arr.updatePrompt"], text["arr.action.Update"]).ShowDialog() == true)
                        Arrangements.Update(item, CaptureArrangement());
                    break;
                case ArrangementAction.Duplicate when request.Workspace is { } item:
                    if (AskWorkspaceName(item.Name) is string copyName) Arrangements.Duplicate(item, copyName);
                    break;
                case ArrangementAction.Delete when request.Workspace is { } item:
                    if (new WorkspaceReviewDialog(this, item.Name, text["arr.deletePrompt"], text["arr.action.Delete"]).ShowDialog() == true)
                        Arrangements.Delete(item);
                    break;
            }
        }
        catch (Exception error) when (IsArrangementError(error))
        {
            ReportArrangementNotice(() => DescribeArrangementError(error));
        }
        finally
        {
            if (!_shutdownStarted)
            {
                view.SetBusy(false);
                RefreshArrangementCatalog();
            }
        }
    }

    private string? AskWorkspaceName(string initial)
    {
        var text = UiText.Instance;
        var dialog = new WorkspaceReviewDialog(this, text["arr.title"], text["arr.name"], text["arr.save"], initial);
        return dialog.ShowDialog() == true ? dialog.NameValue : null;
    }

    private async Task<string?> ReviewWorkspaceAsync(Window owner, SessionArrangement target, bool retry)
    {
        if (_shutdownStarted || _repairInProgress || _restartInProgress || ArrangementCommands.IsActivating)
            return UiText.Instance["arr.issue.Busy"];
        var text = UiText.Instance;
        ActivationPlan plan = ArrangementCommands.Plan(target);
        var dialog = new WorkspaceReviewDialog(owner, text["arr.review"], DescribePlan(plan),
            plan.CanApply ? text["arr.open"] : null);
        if (dialog.ShowDialog() != true || !plan.CanApply)
            return plan.CanApply ? null : DescribePlan(plan);
        ActivationResult result = retry ? await RestoreAsync(target, plan) : await ApplyArrangementAsync(target, plan);
        if (result.Cancelled) return null;
        ReportArrangementNotice(() => DescribeResult(result));
        return DescribeResult(result);
    }
}
