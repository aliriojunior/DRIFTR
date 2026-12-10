using PokeQuad.Library;

namespace PokeQuad.Workspaces;

public sealed class ArrangementCatalog(string directory)
{
    private readonly ArrangementStore<FavoriteList> _favorites = new(directory, "favorites", FavoriteList.Empty, value => value.IsValid());
    // Workspaces and restoration use schema 2 only for a grid arrangement; favorites stay schema 1.
    internal const int ArrangementSchema = 2;
    private readonly ArrangementStore<WorkspaceList> _workspaces = new(directory, "workspaces", WorkspaceList.Empty, value => value.IsValid(),
        value => value.SchemaVersion, ArrangementSchema);
    internal ArrangementStore<RestorationState> Restoration { get; } =
        new(directory, "restoration", RestorationState.Default, value => value.IsValid(), value => value.SchemaVersion, ArrangementSchema);

    public ArrangementRead<FavoriteList> Favorites => _favorites.Read();
    public ArrangementRead<WorkspaceList> Workspaces => _workspaces.Read();

    public void AddFavorite(Favorite favorite) => _favorites.Update(list =>
        list.Items.Contains(favorite) ? list : new([.. list.Items, favorite]));

    public void RemoveFavorite(Favorite favorite) => _favorites.Update(list =>
        new(list.Items.Where(item => item != favorite).ToArray()));

    public void MoveFavorite(Favorite favorite, int offset)
    {
        if (offset is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(offset));
        _favorites.Update(list =>
        {
            var items = list.Items.ToList();
            int index = items.IndexOf(favorite);
            int target = index + offset;
            if (index < 0 || target < 0 || target >= items.Count) return list;
            (items[index], items[target]) = (items[target], items[index]);
            return new(items);
        });
    }

    public SavedWorkspace Create(string name, SessionArrangement arrangement)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var item = new SavedWorkspace("w-" + Guid.NewGuid().ToString("N"), LibraryRules.NormalizeNameOrThrow(name), arrangement, now, now);
        _workspaces.Update(list => new([.. list.Items, item]));
        return item;
    }

    public void Rename(SavedWorkspace original, string name) =>
        Replace(original, item => item with { Name = LibraryRules.NormalizeNameOrThrow(name) });

    public void Update(SavedWorkspace original, SessionArrangement arrangement) =>
        Replace(original, item => item with { Arrangement = arrangement });

    public SavedWorkspace Duplicate(SavedWorkspace original, string name)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SavedWorkspace duplicate = original with { Id = "w-" + Guid.NewGuid().ToString("N"),
            Name = LibraryRules.NormalizeNameOrThrow(name), CreatedUtc = now, ModifiedUtc = now };
        _workspaces.Update(list =>
        {
            RequireCurrent(list, original);
            return new([.. list.Items, duplicate]);
        });
        return duplicate;
    }

    public void Delete(SavedWorkspace original) => _workspaces.Update(list =>
    {
        RequireCurrent(list, original);
        return new(list.Items.Where(item => item.Id != original.Id).ToArray());
    });

    private void Replace(SavedWorkspace original, Func<SavedWorkspace, SavedWorkspace> change) => _workspaces.Update(list =>
    {
        SavedWorkspace current = RequireCurrent(list, original);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SavedWorkspace updated = change(current) with { ModifiedUtc = now > current.ModifiedUtc ? now : current.ModifiedUtc.AddTicks(1) };
        return new(list.Items.Select(item => item.Id == original.Id ? updated : item).ToArray());
    });

    private static SavedWorkspace RequireCurrent(WorkspaceList list, SavedWorkspace original)
    {
        SavedWorkspace? current = list.Items.FirstOrDefault(item => item.Id == original.Id);
        if (current is null || current.ModifiedUtc != original.ModifiedUtc)
            throw new ArrangementConflictException();
        return current;
    }
}
