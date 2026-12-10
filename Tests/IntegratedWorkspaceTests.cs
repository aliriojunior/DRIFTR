using PokeQuad.Controls;
using PokeQuad.Library;
using PokeQuad.Models;
using PokeQuad.Presentation;
using PokeQuad.Sessions;
using PokeQuad.Workspaces;

internal static class IntegratedWorkspaceTests
{
    public static void Run(string root)
    {
        var library = new GameLibrary(LegacyLibraryMapping.CreateInitial(null));
        var game = library.AddGame("Fixture", "http://127.0.0.1:9236/");
        var profile = library.AddProfile(game.Id, "Before rename");
        var model = new SidebarModel();
        var state = ProfileSessionStatus.NotRunning;
        var sessions = new SidebarSessionView(id => id == profile.Id ? state : ProfileSessionStatus.NotRunning,
            _ => SessionPresence.Background, _ => "background", _ => SessionStartDecision.Started, _ => true, 0, 4, null);
        model.SetExpanded(game.Id, false);
        model.Refresh(library, sessions);
        var favorite = new Favorite(FavoriteKind.Profile, profile.Id);
        var row = model.FindAccountRow(profile.Id)!;
        var display = new FavoriteDisplay(favorite, row, row.Name);
        Check(!model.Rows.Contains(row) && display.Row == row, "A favorite can resolve a collapsed group's original account row.");
        state = ProfileSessionStatus.Running;
        library.RenameProfile(profile.Id, "After rename");
        model.Refresh(library, sessions);
        Check(display.Row == model.FindAccountRow(profile.Id) && row.State == SidebarSessionState.Background && row.Name == "After rename",
            "The same favorite row receives state and name changes while collapsed.");
        model.SetExpanded(game.Id, true);
        model.Refresh(library, sessions);
        Check(model.Rows.Contains(row), "Expanding the library shows the exact row used by Favorites.");
        library.RemoveProfile(profile.Id, _ => false);
        model.Refresh(library, sessions);
        Check(model.FindAccountRow(profile.Id) is null, "Deleting the profile removes its row from the shared cache.");

        var catalog = new ArrangementCatalog(root);
        catalog.AddFavorite(favorite);
        catalog.AddFavorite(new Favorite(FavoriteKind.Game, game.Id));
        string path = Path.Combine(root, "favorites.json");
        File.WriteAllText(path, "{");
        var recovered = catalog.Favorites;
        Check(recovered.Status == ArrangementReadStatus.Recovered && recovered.Value.Items.Single() == favorite,
            "The premium projection receives the previous ordered catalog after corruption.");
        Check(UiText.Get("arr.read.Recovered", UiLanguage.English) != UiText.Get("arr.read.Recovered", UiLanguage.Portuguese) &&
            UiText.Get("arr.missing", UiLanguage.English) != UiText.Get("arr.missing", UiLanguage.Portuguese),
            "Missing favorites and persistence recovery have English and Brazilian Portuguese feedback.");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS: " + description);
    }
}
