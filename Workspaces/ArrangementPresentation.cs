using System.Globalization;
using PokeQuad.Library;
using PokeQuad.Presentation;

namespace PokeQuad.Workspaces;

public sealed record FavoriteRow(Favorite Favorite, string Label, bool Missing);
public sealed record FavoriteCandidate(Favorite Favorite, string Label);

/// <summary>Stable-ID projection for Phase 4A. Bind live account status from SidebarModel.Rows.</summary>
public sealed class ArrangementPresentation(ArrangementCatalog catalog, GameLibrary library)
{
    public IReadOnlyList<FavoriteRow> FavoriteRows(ArrangementRead<FavoriteList> read) =>
        read.Value.Items.Select(favorite =>
        {
            string? name = favorite.Kind == FavoriteKind.Game
                ? library.FindGame(favorite.Id)?.DisplayName : library.FindProfile(favorite.Id)?.DisplayName;
            return new FavoriteRow(favorite, name ?? favorite.Id, name is null);
        }).ToArray();

    public IReadOnlyList<FavoriteCandidate> Candidates() =>
        library.Games.Select(game => new FavoriteCandidate(new(FavoriteKind.Game, game.Id), game.DisplayName))
            .Concat(library.Profiles.Select(profile => new FavoriteCandidate(new(FavoriteKind.Profile, profile.Id),
                $"{library.FindGame(profile.GameId)?.DisplayName} / {profile.DisplayName}"))).ToArray();

    public ArrangementRead<FavoriteList> Favorites => catalog.Favorites;
    public ArrangementRead<WorkspaceList> Workspaces => catalog.Workspaces;
}

public sealed class ArrangementText(CultureInfo culture)
{
    public static ArrangementText Current => new(UiText.Instance.Culture);
    private UiLanguage Language => culture.TwoLetterISOLanguageName == "pt" ? UiLanguage.Portuguese : UiLanguage.English;
    private string Text(string key) => UiText.Get(key, Language);

    public string ReadNotice(ArrangementReadStatus status) => status is ArrangementReadStatus.Recovered or
        ArrangementReadStatus.Future or ArrangementReadStatus.Damaged ? Text("arr.read." + status) : "";
    public string Startup(StartupMode mode) => Text("arr.mode." + mode);
    public string Problem(ActivationIssue issue) => Text("arr.issue." + issue);
}
