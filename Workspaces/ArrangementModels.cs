using System.Text.Json.Serialization;
using PokeQuad.Library;
using PokeQuad.Models;
using PokeQuad.Sessions;

namespace PokeQuad.Workspaces;

public enum FavoriteKind { Game, Profile }
public sealed record Favorite(FavoriteKind Kind, string Id);
public sealed record FavoriteList(IReadOnlyList<Favorite> Items)
{
    public static FavoriteList Empty { get; } = new(Array.Empty<Favorite>());
    internal bool IsValid() => Items is { Count: <= 2048 } &&
        Items.All(item => item is not null && Enum.IsDefined(item.Kind) && LibraryRules.IsValidId(item.Id)) &&
        Items.Distinct().Count() == Items.Count;
}

public sealed record ArrangementSession(string ProfileId, string GameId, int? Position);

/// <summary>
/// A grid of more than four positions (arrangement schema 2), filled in reading order. Only the shapes below exist.
/// Builds whose window offers fewer positions refuse such an arrangement as an unavailable position; schema-1
/// readers (DRIFTR 2.0 before Phase 4D) treat the whole document as a future version and never overwrite it.
/// </summary>
public sealed record ArrangementGrid(int Columns, int Rows)
{
    public static IReadOnlyList<ArrangementGrid> Shapes { get; } = [new(3, 2), new(4, 2), new(3, 3), new(4, 3), new(4, 4)];
    [JsonIgnore] public int Cells => Columns * Rows;
    internal bool IsValid() => Shapes.Contains(this);
}

// A null position means the browser should run in the background.
public sealed record SessionArrangement(
    LayoutMode Layout, int SelectedPosition, int DuoFirst, int DuoSecond,
    DuoOrientation DuoOrientation, ThreeSessionLayout ThreeLayout, int ThreeLargePosition,
    IReadOnlyList<ArrangementSession> Sessions, int? ThreeOmittedPosition = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ArrangementGrid? Grid = null)
{
    /// <summary>The persisted schema this arrangement needs: 1 (SOLO-QUAD, positions 1-4) or 2 (a grid).</summary>
    internal int SchemaVersion => Grid is null ? 1 : 2;

    private static bool ValidPosition(int position) => position is >= 1 and <= LayoutSlots.DefaultSlotCount;

    internal bool IsValid()
    {
        if (!Enum.IsDefined(Layout) || !Enum.IsDefined(DuoOrientation) || !Enum.IsDefined(ThreeLayout) ||
            !ValidPosition(DuoFirst) || !ValidPosition(DuoSecond) ||
            DuoFirst == DuoSecond || (ThreeOmittedPosition is int omitted && !ValidPosition(omitted)) || !ValidPosition(ThreeLargePosition) || Sessions is not { Count: <= 2048 })
            return false;
        // Without a grid nothing changes: positions 1-4. A grid is carried by the QUAD layout (its fallback) and
        // allows positions 1 to its cell count, never more than the 16 positions a window can have.
        if (Grid is not null && (!Grid.IsValid() || Layout != LayoutMode.Quad)) return false;
        int maximum = Grid?.Cells ?? LayoutSlots.DefaultSlotCount;
        bool Valid(int position) => position >= 1 && position <= maximum;
        if (!Valid(SelectedPosition)) return false;
        return Sessions.All(item => item is not null && LibraryRules.IsValidId(item.ProfileId) &&
            LibraryRules.IsValidId(item.GameId) && (item.Position is null || Valid(item.Position.Value))) &&
            Sessions.Select(item => item.ProfileId).Distinct(StringComparer.Ordinal).Count() == Sessions.Count &&
            Sessions.Where(item => item.Position.HasValue).GroupBy(item => item.Position).All(group => group.Count() == 1);
    }
}

public sealed record SavedWorkspace(string Id, string Name, SessionArrangement Arrangement,
    DateTimeOffset CreatedUtc, DateTimeOffset ModifiedUtc);
public sealed record WorkspaceList(IReadOnlyList<SavedWorkspace> Items)
{
    public static WorkspaceList Empty { get; } = new(Array.Empty<SavedWorkspace>());
    internal int SchemaVersion => Items.Max(item => (int?)item.Arrangement.SchemaVersion) ?? 1;
    internal bool IsValid() => Items is { Count: <= 512 } &&
        Items.All(item => item is not null && LibraryRules.IsValidId(item.Id) &&
            LibraryRules.TryNormalizeName(item.Name, out string name, out _) && name == item.Name &&
            item.CreatedUtc != default && item.ModifiedUtc >= item.CreatedUtc && item.Arrangement?.IsValid() == true) &&
        Items.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() == Items.Count;
}

public enum StartupMode { Legacy, RestoreLast, OpenWorkspace, Empty }

public sealed record RestorationState(StartupMode Mode, string? WorkspaceId, SessionArrangement? Last,
    Guid? InterruptedAttempt, SessionArrangement? RetryArrangement)
{
    public static RestorationState Default { get; } = new(StartupMode.Legacy, null, null, null, null);
    internal int SchemaVersion => Math.Max(Last?.SchemaVersion ?? 1, RetryArrangement?.SchemaVersion ?? 1);
    internal bool IsValid() => Enum.IsDefined(Mode) &&
        (Mode == StartupMode.OpenWorkspace ? LibraryRules.IsValidId(WorkspaceId) : WorkspaceId is null) &&
        (Last is null || Last.IsValid()) &&
        (InterruptedAttempt is null ? RetryArrangement is null : InterruptedAttempt != Guid.Empty && RetryArrangement?.IsValid() == true);
}
