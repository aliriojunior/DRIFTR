using PokeQuad.Services;

namespace PokeQuad.Sessions;

/// <summary>Visible grids for high-capacity entitlements. The value is the number of positions shown.</summary>
public enum SessionGrid
{
    Six = 6,
    Eight = 8,
    Nine = 9,
    Twelve = 12,
    Sixteen = 16
}

/// <summary>Pure placements for session grids (index = position - 1), in reading order.</summary>
public static class SessionGridLayout
{
    public static (int Columns, int Rows) Shape(SessionGrid grid) => grid switch
    {
        SessionGrid.Six => (3, 2),
        SessionGrid.Eight => (4, 2),
        SessionGrid.Nine => (3, 3),
        SessionGrid.Twelve => (4, 3),
        SessionGrid.Sixteen => (4, 4),
        _ => throw new ArgumentOutOfRangeException(nameof(grid))
    };

    /// <summary>The persisted (schema 2) form of a grid.</summary>
    public static Workspaces.ArrangementGrid ToArrangement(SessionGrid grid)
    {
        (int columns, int rows) = Shape(grid);
        return new(columns, rows);
    }

    /// <summary>The grid a saved shape names, or null for a shape this build does not offer.</summary>
    public static SessionGrid? FromArrangement(Workspaces.ArrangementGrid saved) =>
        Enum.GetValues<SessionGrid>().Cast<SessionGrid?>().FirstOrDefault(grid => Shape(grid!.Value) == (saved.Columns, saved.Rows));

    public static IReadOnlyList<PanelPlacement> Placements(SessionGrid grid, int positionCount)
    {
        (int columns, _) = Shape(grid);
        int cells = (int)grid;
        if (positionCount < cells || positionCount > LayoutSlots.MaxSlotCount) throw new ArgumentOutOfRangeException(nameof(positionCount));
        return Enumerable.Range(0, positionCount)
            .Select(index => index < cells
                ? new PanelPlacement(true, index / columns, index % columns, 1, 1)
                : new PanelPlacement(false, 0, 0, 1, 1))
            .ToArray();
    }
}
