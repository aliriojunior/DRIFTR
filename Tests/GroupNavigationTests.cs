using PokeQuad.Library;
using PokeQuad.Presentation;

/// <summary>
/// DRIFTR 2.0.1: the top bar's numbered buttons (and Ctrl+1-4) are relative to the active game group. Button N is the
/// group's N-th saved account, resolved by stable game and profile ids; positions stay global. Pure state only:
/// synthetic library, positions and session states, no window, WebView2, profile data or network.
/// </summary>
static class GroupNavigationTests
{
    public static void Run()
    {
        TestReportedScenario();
        TestSwitchingGroupsAndHighlight();
        TestSessionStatesAndPlanLocks();
        TestReorderingMovesAndRemoval();
        TestDeletedGroupAndUnknownSelections();
        TestSixteenPositionsAndWorkspaceSwitch();
        TestTargetsArePure();
        TestTexts();
    }

    /// <summary>A synthetic window: where each profile's session sits and which browsers are open.</summary>
    sealed class Scene
    {
        public readonly GameLibrary Library = new(LegacyLibraryMapping.CreateInitial(null));
        public readonly GroupNavigation Navigation = new();
        public readonly Dictionary<string, int> Positions = [];
        public readonly HashSet<string> Running = [];
        public int PlanPositions = 16;
        public int PlanButtons = 4;

        public void Place(string profileId, int position)
        {
            foreach (string existing in Positions.Where(pair => pair.Value == position).Select(pair => pair.Key).ToArray())
                Positions.Remove(existing);
            Positions[profileId] = position;
            Running.Add(profileId);
        }

        public string? ProfileAt(int position) => Positions.FirstOrDefault(pair => pair.Value == position).Key;

        public IReadOnlyList<GroupNavigationTarget> Targets(int selectedPosition) =>
            Navigation.Targets(
                Library,
                ProfileAt(selectedPosition),
                id => Positions.TryGetValue(id, out int position) ? position : null,
                Running.Contains,
                position => position >= 1 && position <= PlanPositions,
                PlanButtons);
    }

    /// <summary>Main game: four accounts in positions 1-4. PokeIo: one account in position 5.</summary>
    static (Scene Scene, string[] Main, LibraryGame PokeIo, LibraryProfile Poke) ReportedScene()
    {
        var scene = new Scene();
        string[] main = scene.Library.ProfilesOf(LibraryRules.BuiltInGameId).Select(profile => profile.Id).ToArray();
        for (int index = 0; index < main.Length; index++) scene.Place(main[index], index + 1);
        LibraryGame pokeIo = scene.Library.AddGame("PokeIo", "https://pokeio.example/");
        LibraryProfile poke = scene.Library.AddProfile(pokeIo.Id, "PokeIo Account 1");
        scene.Place(poke.Id, 5);
        return (scene, main, pokeIo, poke);
    }

    static void TestReportedScenario()
    {
        (Scene scene, string[] main, LibraryGame pokeIo, LibraryProfile poke) = ReportedScene();

        // Selecting PokeIo Account 1 (shown in position 5) makes PokeIo the active group.
        Check(scene.Navigation.SelectProfile(scene.Library, poke.Id) && scene.Navigation.ActiveGameId == pokeIo.Id,
            "Selecting a PokeIo account makes PokeIo the active game group.");
        IReadOnlyList<GroupNavigationTarget> targets = scene.Targets(5);
        Check(targets.Count == GroupNavigation.ButtonCount && targets.Select(target => target.Number).SequenceEqual([1, 2, 3, 4]),
            "There are always four numbered targets, numbered 1-4.");
        Check(targets[0] is { ProfileId: var id, GameId: var game, Position: 5, Availability: GroupNavigationAvailability.InPosition, IsEnabled: true, IsSelected: true } &&
              id == poke.Id && game == pokeIo.Id,
            "With PokeIo active, button 1 shows PokeIo Account 1 (global position 5), not Main game Account 1.");
        Check(targets.Skip(1).All(target => target.Availability == GroupNavigationAvailability.NoAccount && !target.IsEnabled && target.ProfileId is null),
            "Buttons 2-4 are disabled: PokeIo has no second, third or fourth account.");
        Check(!targets.Any(target => main.Contains(target.ProfileId)),
            "No PokeIo button resolves to a Main game account.");
    }

    static void TestSwitchingGroupsAndHighlight()
    {
        (Scene scene, string[] main, LibraryGame pokeIo, LibraryProfile poke) = ReportedScene();
        scene.Navigation.SelectProfile(scene.Library, poke.Id);

        // Back to Main game by selecting its second account (position 2).
        Check(scene.Navigation.SelectProfile(scene.Library, main[1]) && scene.Navigation.ActiveGameId == LibraryRules.BuiltInGameId,
            "Selecting a Main game account switches the group back.");
        IReadOnlyList<GroupNavigationTarget> targets = scene.Targets(2);
        Check(targets.Select(target => target.ProfileId).SequenceEqual(main) && targets.Select(target => target.Position).SequenceEqual([1, 2, 3, 4]),
            "Main game restores its own navigation: buttons 1-4 show its accounts in positions 1-4.");
        Check(targets.Select(target => target.IsSelected).SequenceEqual([false, true, false, false]),
            "Only the button of the selected account is highlighted.");
        Check(!scene.Navigation.SelectProfile(scene.Library, main[3]),
            "Selecting another account of the active group does not change the group.");

        // Selecting the PokeIo group itself (its sidebar row) while a Main game account is still selected.
        Check(scene.Navigation.SelectGame(pokeIo.Id) && !scene.Navigation.SelectGame(pokeIo.Id),
            "Selecting a game group changes the context once; selecting it again is not a change.");
        targets = scene.Targets(2);
        Check(targets[0].ProfileId == poke.Id && targets[0].Position == 5 && targets.All(target => !target.IsSelected),
            "A chosen group without one of its accounts selected highlights no button.");
        targets = scene.Targets(5);
        Check(targets[0].IsSelected, "Selecting PokeIo Account 1's position highlights button 1.");
    }

    static void TestSessionStatesAndPlanLocks()
    {
        (Scene scene, string[] main, LibraryGame pokeIo, LibraryProfile poke) = ReportedScene();
        LibraryProfile second = scene.Library.AddProfile(pokeIo.Id, "PokeIo Account 2");
        LibraryProfile third = scene.Library.AddProfile(pokeIo.Id, "PokeIo Account 3");
        scene.Running.Add(second.Id);  // open browser, no position: background
        scene.Navigation.SelectGame(pokeIo.Id);

        IReadOnlyList<GroupNavigationTarget> targets = scene.Targets(5);
        Check(targets[1] is { Availability: GroupNavigationAvailability.Background, IsEnabled: true, Position: null } && targets[1].ProfileId == second.Id,
            "A background session of the group is enabled and has no position (the button brings it into view).");
        Check(targets[2] is { Availability: GroupNavigationAvailability.NotRunning, IsEnabled: false, Position: null } && targets[2].ProfileId == third.Id,
            "A saved account that is not running is disabled.");
        Check(targets[3].Availability == GroupNavigationAvailability.NoAccount, "A missing fourth account is disabled.");

        // Stopping PokeIo Account 1 disables button 1 instead of falling back to another group's position.
        scene.Positions.Remove(poke.Id);
        scene.Running.Remove(poke.Id);
        targets = scene.Targets(1);
        Check(targets[0] is { Availability: GroupNavigationAvailability.NotRunning, IsEnabled: false, IsSelected: false } && targets[0].ProfileId == poke.Id,
            "A stopped session disables its button; it never resolves to Main game Account 1.");

        // FREE: one position and one button; buttons 2-4 are locked whatever the group holds.
        scene.Place(poke.Id, 1);
        scene.PlanPositions = 1;
        scene.PlanButtons = 1;
        targets = scene.Targets(1);
        Check(targets[0] is { Availability: GroupNavigationAvailability.InPosition, Position: 1 } &&
              targets.Skip(1).All(target => target.Availability == GroupNavigationAvailability.Locked && !target.IsEnabled),
            "On FREE, buttons 2-4 are locked even when the group has more accounts.");

        // A position outside the plan (e.g. after a downgrade) is never offered as a target.
        scene.PlanPositions = 4;
        scene.PlanButtons = 4;
        scene.Place(second.Id, 9);
        targets = scene.Targets(1);
        Check(targets[1] is { Position: null, Availability: GroupNavigationAvailability.Background },
            "A session in a position the plan does not allow is not offered as that position.");
        scene.Running.Remove(second.Id);
        Check(scene.Targets(1)[1].Availability == GroupNavigationAvailability.NotRunning,
            "Without an open browser it is not running.");
        Check(scene.Targets(1).All(target => target.Position is null or (>= 1 and <= 4)),
            "Targets only use positions the plan allows.");
        scene.PlanButtons = 0;
        Check(scene.Targets(1)[0].Availability != GroupNavigationAvailability.Locked && scene.Targets(1)[1].Availability == GroupNavigationAvailability.Locked,
            "At least button 1 is always available to the plan.");
        _ = main;
    }

    static void TestReorderingMovesAndRemoval()
    {
        (Scene scene, string[] main, LibraryGame pokeIo, LibraryProfile poke) = ReportedScene();
        LibraryProfile second = scene.Library.AddProfile(pokeIo.Id, "PokeIo Account 2");
        scene.Place(second.Id, 6);
        scene.Navigation.SelectProfile(scene.Library, second.Id);

        IReadOnlyList<GroupNavigationTarget> targets = scene.Targets(6);
        Check(targets[0].ProfileId == poke.Id && targets[1].ProfileId == second.Id && targets[1].IsSelected,
            "Buttons follow the group's library order.");

        scene.Library.MoveProfile(second.Id, -1);
        targets = scene.Targets(6);
        Check(targets[0] is { Position: 6, IsSelected: true } && targets[0].ProfileId == second.Id && targets[1].ProfileId == poke.Id && targets[1].Position == 5,
            "Reordering the group's accounts reorders the buttons and the highlight follows the account.");

        scene.Library.MoveGame(pokeIo.Id, -1);
        scene.Library.RenameGame(pokeIo.Id, "PokeIo renamed");
        Check(scene.Navigation.ActiveGameId == pokeIo.Id && scene.Targets(6)[0].ProfileId == second.Id,
            "Moving or renaming games keeps the active group (it is remembered by id).");

        scene.Library.MoveProfile(main[3], -3);
        Check(scene.Targets(6).Select(target => target.ProfileId).SequenceEqual([second.Id, poke.Id, null, null]),
            "Reordering another group never changes this group's buttons.");

        // The session moves to another position (e.g. shown elsewhere): the button follows the profile.
        scene.Place(second.Id, 3);
        targets = scene.Targets(3);
        Check(targets[0] is { Position: 3, IsSelected: true } && targets[0].ProfileId == second.Id,
            "When a session moves to another position, its button follows it.");

        // Removing a stopped account: the buttons close up; nothing points at the removed id.
        scene.Positions.Remove(poke.Id);
        scene.Running.Remove(poke.Id);
        scene.Library.RemoveProfile(poke.Id, scene.Running.Contains);
        targets = scene.Targets(3);
        Check(targets[0].ProfileId == second.Id && targets.Skip(1).All(target => target.Availability == GroupNavigationAvailability.NoAccount),
            "Removing an account closes up the group's buttons.");
        Check(targets.All(target => target.ProfileId != poke.Id), "No button refers to a removed account.");
    }

    static void TestDeletedGroupAndUnknownSelections()
    {
        (Scene scene, string[] main, LibraryGame pokeIo, LibraryProfile poke) = ReportedScene();
        scene.Navigation.SelectProfile(scene.Library, poke.Id);
        scene.Positions.Remove(poke.Id);
        scene.Running.Remove(poke.Id);
        scene.Library.RemoveGame(pokeIo.Id, scene.Running.Contains);

        IReadOnlyList<GroupNavigationTarget> targets = scene.Targets(3);
        Check(scene.Navigation.EffectiveGameId(scene.Library, main[2]) == LibraryRules.BuiltInGameId &&
              targets.Select(target => target.ProfileId).SequenceEqual(main) && targets[2].IsSelected,
            "After its group is deleted, navigation falls back to the selected account's group.");
        Check(scene.Navigation.EffectiveGameId(scene.Library, null) == LibraryRules.BuiltInGameId &&
              scene.Targets(7).Select(target => target.ProfileId).SequenceEqual(main),
            "With nothing selected, navigation falls back to the first (built-in) game.");
        Check(scene.Navigation.SelectProfile(scene.Library, main[0]) && scene.Navigation.ActiveGameId == LibraryRules.BuiltInGameId,
            "Selecting an account after a deletion sets the context normally again.");

        Check(!scene.Navigation.SelectGame(null) && !scene.Navigation.SelectGame(string.Empty) &&
              !scene.Navigation.SelectProfile(scene.Library, null) && !scene.Navigation.SelectProfile(scene.Library, "profile-unknown") &&
              scene.Navigation.ActiveGameId == LibraryRules.BuiltInGameId,
            "Empty or unknown selections never change the active group.");

        var fresh = new GroupNavigation();
        Check(fresh.ActiveGameId is null && fresh.EffectiveGameId(scene.Library, null) == LibraryRules.BuiltInGameId,
            "A new window starts on the built-in game until something is selected.");
    }

    static void TestSixteenPositionsAndWorkspaceSwitch()
    {
        var scene = new Scene();
        string[] main = scene.Library.ProfilesOf(LibraryRules.BuiltInGameId).Select(profile => profile.Id).ToArray();
        LibraryGame alpha = scene.Library.AddGame("Alpha", "https://alpha.example/");
        LibraryGame beta = scene.Library.AddGame("Beta", "https://beta.example/");
        var groups = new[] { main, Enumerable.Range(1, 6).Select(n => scene.Library.AddProfile(alpha.Id, $"Alpha {n}").Id).ToArray(),
                             Enumerable.Range(1, 6).Select(n => scene.Library.AddProfile(beta.Id, $"Beta {n}").Id).ToArray() };
        int position = 1;
        foreach (string id in groups.SelectMany(group => group)) if (position <= 16) scene.Place(id, position++);

        scene.Navigation.SelectProfile(scene.Library, groups[2][3]);
        IReadOnlyList<GroupNavigationTarget> targets = scene.Targets(14);
        Check(targets.Select(target => target.Position).SequenceEqual(new int?[] { 11, 12, 13, 14 }) && targets[3].IsSelected,
            "With 16 positions in use, Beta's buttons 1-4 resolve to its own positions 11-14.");
        Check(scene.Navigation.SelectProfile(scene.Library, groups[1][5]) &&
              scene.Targets(10).Select(target => target.Position).SequenceEqual(new int?[] { 5, 6, 7, 8 }),
            "Alpha's buttons show its first four accounts even when its fifth and sixth also run.");

        // Switching to a saved workspace rearranges the positions; the chosen group stays and buttons re-resolve.
        scene.Positions.Clear();
        scene.Running.Clear();
        scene.Place(groups[1][1], 1);
        scene.Place(groups[1][0], 8);
        scene.Place(main[0], 2);
        targets = scene.Targets(1);
        Check(scene.Navigation.ActiveGameId == alpha.Id &&
              targets.Select(target => target.Position).SequenceEqual(new int?[] { 8, 1, null, null }) &&
              targets.Select(target => target.Availability).SequenceEqual([
                  GroupNavigationAvailability.InPosition, GroupNavigationAvailability.InPosition,
                  GroupNavigationAvailability.NotRunning, GroupNavigationAvailability.NotRunning]) &&
              targets[1].IsSelected,
            "After a workspace switch the active group's buttons resolve to the new positions.");
    }

    static void TestTargetsArePure()
    {
        (Scene scene, string[] _, LibraryGame pokeIo, LibraryProfile _) = ReportedScene();
        scene.Navigation.SelectGame(pokeIo.Id);
        GameLibrarySnapshot before = scene.Library.ToSnapshot();
        var positions = new Dictionary<string, int>(scene.Positions);
        var running = new HashSet<string>(scene.Running);
        for (int selected = 1; selected <= 16; selected++) _ = scene.Targets(selected);
        GameLibrarySnapshot after = scene.Library.ToSnapshot();
        Check(before.Games.SequenceEqual(after.Games) && before.Profiles.SequenceEqual(after.Profiles) &&
              positions.OrderBy(pair => pair.Key).SequenceEqual(scene.Positions.OrderBy(pair => pair.Key)) &&
              running.SetEquals(scene.Running) && scene.Navigation.ActiveGameId == pokeIo.Id,
            "Resolving targets changes no library entry, position, session or group.");
    }

    static void TestTexts()
    {
        UiText text = UiText.Instance;
        UiLanguage original = text.Language;
        try
        {
            foreach (UiLanguage language in new[] { UiLanguage.English, UiLanguage.Portuguese })
            {
                text.Language = language;
                foreach (string key in new[] { "top.group.account", "top.group.background", "top.group.notRunning" })
                {
                    string value = text.Format(key, 2, "PokeIo", "Alt two");
                    Check(value.Contains("PokeIo") && value.Contains("Alt two") && value.Contains('2') && !value.Contains('{'),
                        $"{language} {key} names the group, the number and the account.");
                }
                string none = text.Format("top.group.none", 3, "PokeIo");
                Check(none.Contains("PokeIo") && none.Contains('3') && !none.Contains('{'), $"{language} top.group.none names the group and the number.");
            }
        }
        finally
        {
            text.Language = original;
        }
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS: {message}");
    }
}
