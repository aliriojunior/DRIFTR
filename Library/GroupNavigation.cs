namespace PokeQuad.Library;

/// <summary>
/// The active game group of the window and the targets of the top bar's numbered buttons (and Ctrl+1-4).
///
/// Numbered navigation is relative to the active game group: button N is the group's N-th saved account in
/// library order, identified by its stable profile id, not by the global layout position its session happens
/// to occupy. Positions stay global (SOLO to SIXTEEN layouts are unchanged); only the buttons resolve through
/// the group. The active group is remembered by game id, so reordering, renaming, adding or removing accounts
/// never redirects a button to another group, and a deleted group falls back safely.
///
/// Pure state: no UI, no sessions are started, stopped, reloaded or moved here.
/// </summary>
public sealed class GroupNavigation
{
    public const int ButtonCount = 4;

    /// <summary>The game chosen by the user (selecting one of its accounts, or the game itself).</summary>
    public string? ActiveGameId { get; private set; }

    /// <summary>Selecting a game group (its row in the sidebar). Returns whether the context changed.</summary>
    public bool SelectGame(string? gameId)
    {
        if (string.IsNullOrEmpty(gameId) || gameId == ActiveGameId) return false;
        ActiveGameId = gameId;
        return true;
    }

    /// <summary>Selecting an account (in the layout, the sidebar, a button or a shortcut) makes its game active.</summary>
    public bool SelectProfile(GameLibrary library, string? profileId) =>
        profileId is not null && library.FindProfile(profileId) is { } profile && SelectGame(profile.GameId);

    /// <summary>
    /// The game group the buttons currently follow: the chosen game while it still exists; otherwise the game of
    /// the account shown in the selected position; otherwise the first game (the built-in one).
    /// </summary>
    public string? EffectiveGameId(GameLibrary library, string? selectedProfileId)
    {
        if (ActiveGameId is not null && library.FindGame(ActiveGameId) is not null) return ActiveGameId;
        if (selectedProfileId is not null && library.FindProfile(selectedProfileId) is { } profile) return profile.GameId;
        return library.Games.FirstOrDefault()?.Id;
    }

    /// <summary>
    /// Button 1-4 of the effective group. <paramref name="positionOf"/> is the workspace position of a profile
    /// (shown, starting or reserved after a failed start); <paramref name="isRunning"/> says whether its browser
    /// is open (a background session can be brought into view); <paramref name="canUsePosition"/> is the plan's
    /// position rule; <paramref name="planButtons"/> is how many buttons the plan unlocks (FREE 1, otherwise 4).
    /// </summary>
    public IReadOnlyList<GroupNavigationTarget> Targets(
        GameLibrary library,
        string? selectedProfileId,
        Func<string, int?> positionOf,
        Func<string, bool> isRunning,
        Func<int, bool> canUsePosition,
        int planButtons)
    {
        string? gameId = EffectiveGameId(library, selectedProfileId);
        IReadOnlyList<LibraryProfile> profiles = gameId is null ? [] : library.ProfilesOf(gameId);
        var targets = new GroupNavigationTarget[ButtonCount];
        for (int index = 0; index < ButtonCount; index++)
        {
            int number = index + 1;
            LibraryProfile? profile = index < profiles.Count ? profiles[index] : null;
            bool planAllowed = number <= Math.Clamp(planButtons, 1, ButtonCount);
            int? position = profile is null ? null : positionOf(profile.Id);
            bool usablePosition = position is int value && canUsePosition(value);
            // An open browser without a usable position (none, or one the plan no longer allows) is in the background.
            bool background = profile is not null && !usablePosition && isRunning(profile.Id);
            GroupNavigationAvailability availability =
                !planAllowed ? GroupNavigationAvailability.Locked
                : profile is null ? GroupNavigationAvailability.NoAccount
                : usablePosition ? GroupNavigationAvailability.InPosition
                : background ? GroupNavigationAvailability.Background
                : GroupNavigationAvailability.NotRunning;
            targets[index] = new GroupNavigationTarget(
                number, gameId, profile?.Id, profile?.DisplayName, usablePosition ? position : null, availability,
                IsSelected: profile is not null && profile.Id == selectedProfileId && usablePosition);
        }
        return targets;
    }
}

public enum GroupNavigationAvailability
{
    /// <summary>The plan does not include this button (FREE: buttons 2-4).</summary>
    Locked,
    /// <summary>The group has fewer saved accounts than this number.</summary>
    NoAccount,
    /// <summary>Saved, but no browser is open and no position is reserved for it.</summary>
    NotRunning,
    /// <summary>Its session holds a usable position (shown, starting, or showing a start error with Retry).</summary>
    InPosition,
    /// <summary>Its browser runs in the background; the button brings it into the selected position.</summary>
    Background
}

/// <summary>What numbered button <see cref="Number"/> shows when clicked, in the effective game group.</summary>
public sealed record GroupNavigationTarget(
    int Number,
    string? GameId,
    string? ProfileId,
    string? DisplayName,
    int? Position,
    GroupNavigationAvailability Availability,
    bool IsSelected)
{
    public bool IsEnabled => Availability is GroupNavigationAvailability.InPosition or GroupNavigationAvailability.Background;
}
