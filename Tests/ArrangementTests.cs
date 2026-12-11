using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using PokeQuad.Library;
using PokeQuad.Models;
using PokeQuad.Sessions;
using PokeQuad.Workspaces;
using static DynamicSessionTests;

static class ArrangementTests
{
    private static int _checks;
    private static readonly SessionArrangement Empty = new(LayoutMode.Quad, 2, 1, 2,
        DuoOrientation.Vertical, ThreeSessionLayout.ThreeRows, 2, []);

    public static Task RunAsync(string root)
    {
        SingleThreadContext.Run(async () =>
        {
            await CatalogAsync(Path.Combine(root, "catalog"));
            Recovery(Path.Combine(root, "recovery"));
            await RestorationAsync(Path.Combine(root, "startup"));
            await ActivationAsync(Path.Combine(root, "sessions"));
            Presentation();
        });
        Console.WriteLine($"Phase 4B arrangements: {_checks} checks passed.");
        return Task.CompletedTask;
    }

    private static async Task CatalogAsync(string root)
    {
        var catalog = new ArrangementCatalog(root);
        var library = new GameLibrary(LegacyLibraryMapping.CreateInitial(null));
        var game = library.AddGame("Fixture", "http://127.0.0.1:9236/");
        var profile = library.AddProfile(game.Id, "Fixture account");
        Favorite f1 = new(FavoriteKind.Game, game.Id);
        Favorite f2 = new(FavoriteKind.Profile, profile.Id);
        catalog.AddFavorite(f1);
        catalog.AddFavorite(f2);
        catalog.AddFavorite(f1);
        catalog.MoveFavorite(f2, -1);
        Check(new ArrangementCatalog(root).Favorites.Value.Items.SequenceEqual([f2, f1]), "Stable favorite order, persistence and uniqueness");
        library.RenameGame(game.Id, "Game renamed");
        library.RenameProfile(profile.Id, "Account renamed");
        var view = new ArrangementPresentation(catalog, library);
        Check(view.FavoriteRows(catalog.Favorites).Select(item => item.Label).SequenceEqual(["Account renamed", "Game renamed"]),
            "Rename resolves via stable IDs");
        library.RemoveProfile(profile.Id, _ => false);
        Check(view.FavoriteRows(catalog.Favorites)[0].Missing, "A missing favorite remains removable");
        catalog.RemoveFavorite(f2);
        Check(catalog.Favorites.Value.Items.SequenceEqual([f1]), "Favorite removal persists");

        string marker = Path.Combine(root, "Profiles", "Account1", "synthetic-keep");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        File.WriteAllText(marker, "preserve");
        SavedWorkspace first = catalog.Create("Organização", Empty);
        catalog.Rename(first, "Renamed");
        Check(catalog.Workspaces.Value.Items.Single().Name == "Renamed", "Workspace rename persists");
        AssertThrows<ArrangementConflictException>(() => catalog.Update(first, Empty));
        SavedWorkspace current = catalog.Workspaces.Value.Items.Single();
        catalog.Update(current, Empty with { Layout = LayoutMode.Solo });
        current = catalog.Workspaces.Value.Items.Single();
        SavedWorkspace duplicate = catalog.Duplicate(current, "Copy");
        Check(duplicate.Id != current.Id && duplicate.Arrangement.Layout == LayoutMode.Solo &&
            current.CreatedUtc == first.CreatedUtc && current.ModifiedUtc > first.ModifiedUtc, "Update and duplicate preserve independent identity");
        catalog.Delete(current);
        Check(catalog.Workspaces.Value.Items.Single().Id == duplicate.Id && File.ReadAllText(marker) == "preserve",
            "Deleting a workspace preserves 1.x profile data");

        await Task.WhenAll(Enumerable.Range(0, 24).Select(index => Task.Run(() =>
            new ArrangementCatalog(root).AddFavorite(new(FavoriteKind.Profile, $"test-{index}")))));
        Check(catalog.Favorites.Value.Items.Count == 25, "Concurrent transactions retain all unique writes");
        using Process firstWriter = Worker(root, "writer-a");
        using Process secondWriter = Worker(root, "writer-b");
        await Task.WhenAll(firstWriter.WaitForExitAsync(), secondWriter.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(20));
        Check(firstWriter.ExitCode == 0 && secondWriter.ExitCode == 0 && catalog.Favorites.Value.Items.Count == 41,
            "Two processes retain all writes to the same favorites document");
        Check(!Directory.EnumerateFiles(root, "*.tmp").Any(), "Completed writes leave no temporary files");
    }

    private static void Recovery(string root)
    {
        var catalog = new ArrangementCatalog(root);
        Favorite first = new(FavoriteKind.Game, "game-one");
        catalog.AddFavorite(first);
        catalog.AddFavorite(new(FavoriteKind.Game, "game-two"));
        string path = Path.Combine(root, "favorites.json");
        string valid = File.ReadAllText(path);
        File.WriteAllText(path, valid.Replace("game-two", "game-six"));
        Check(catalog.Favorites.Status == ArrangementReadStatus.Recovered &&
            catalog.Favorites.Value.Items.SequenceEqual([first]), "Checksum detects a syntactically valid edit and reads the backup");
        catalog.AddFavorite(new(FavoriteKind.Game, "game-three"));
        Check(Directory.EnumerateFiles(root, "*.damaged-*").Count() == 1 &&
            catalog.Favorites.Status == ArrangementReadStatus.Loaded, "Repair preserves original damaged bytes");
        File.WriteAllText(path, "{");
        File.WriteAllText(path + ".bak", "{");
        Check(catalog.Favorites.Status == ArrangementReadStatus.Damaged, "Unrecoverable corruption is reported");
        AssertThrows<ArrangementReadOnlyException>(() => catalog.RemoveFavorite(first));

        JsonNode newer = JsonNode.Parse(valid)!;
        newer["schemaVersion"] = 42;
        File.WriteAllText(path, newer.ToJsonString());
        byte[] expected = File.ReadAllBytes(path);
        Check(catalog.Favorites.Status == ArrangementReadStatus.Future, "Unsupported future schema is identified");
        AssertThrows<ArrangementReadOnlyException>(() => catalog.AddFavorite(first));
        Check(File.ReadAllBytes(path).SequenceEqual(expected), "Future document is byte-for-byte unchanged");
    }

    private static async Task RestorationAsync(string root)
    {
        var catalog = new ArrangementCatalog(root);
        var first = new StartupRestoration(catalog);
        Check(first.Load().Disposition == StartupDisposition.Legacy, "Unconfigured launch keeps legacy behavior");
        first.Configure(StartupMode.Empty, null);
        Check(first.GetRequest().Disposition == StartupDisposition.Empty, "Empty startup opens no arrangement");
        first.Configure(StartupMode.RestoreLast, null);
        Check(first.GetRequest().Disposition == StartupDisposition.MissingTarget, "Missing snapshot is reported");
        first.Checkpoint(Empty);
        Check(first.GetRequest().Disposition == StartupDisposition.Activate, "Previous snapshot selected");
        var other = new StartupRestoration(catalog);
        other.Load();
        first.Begin(Empty);
        AssertThrows<ArrangementConflictException>(() => other.Begin(Empty));
        var restarted = new StartupRestoration(catalog);
        Check(restarted.Load().Disposition == StartupDisposition.ManualRetry, "An interrupted process suppresses automatic startup");
        restarted.Checkpoint(Empty with { SelectedPosition = 3 });
        Check(restarted.State.RetryArrangement?.SelectedPosition == 2, "Interrupted arrangement survives checkpoint");
        Guid retry = restarted.Begin(restarted.GetRequest().Arrangement!);
        restarted.Finish(retry, Empty with { SelectedPosition = 4 });
        Check(new StartupRestoration(catalog).Load().Arrangement?.SelectedPosition == 4, "Clean retry clears pending attempt and saves layout");

        SavedWorkspace workspace = catalog.Create("Startup", Empty);
        restarted.Configure(StartupMode.OpenWorkspace, workspace.Id);
        Check(restarted.GetRequest().Disposition == StartupDisposition.Activate, "Configured startup workspace resolves by ID");
        catalog.Delete(workspace);
        Check(restarted.GetRequest().Disposition == StartupDisposition.MissingTarget, "Deleted startup workspace is reported");
        restarted.Configure(StartupMode.RestoreLast, null);
        using Process crashed = Worker(root, "interrupted");
        await crashed.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Check(crashed.ExitCode == 17 && new StartupRestoration(catalog).Load().Disposition == StartupDisposition.ManualRetry,
            "A process exiting immediately after the durable marker leaves a manual retry");
    }

    private static async Task ActivationAsync(string root)
    {
        var library = new GameLibrary(LegacyLibraryMapping.CreateInitial(null));
        var game = library.AddGame("Fixture", "http://127.0.0.1:9236/");
        ProfileRegistry registry = ProfileRegistry.CreateLegacy(slot => Path.Combine(root, $"Account{slot}"));
        ArrangementSession Add(string name, int? position)
        {
            var profile = library.AddProfile(game.Id, name);
            registry.Add(LegacyLibraryMapping.ToSavedProfile(profile, root, slot => Path.Combine(root, $"Account{slot}")));
            return new(profile.Id, game.Id, position);
        }

        ArrangementSession first = Add("First", 2);
        ArrangementSession second = Add("Second", null);
        ArrangementSession failed = Add("Failed", 1);
        ArrangementSession missing = Add("Missing", 3);
        ArrangementSession extra = Add("Extra", 4);
        ArrangementSession fifth = Add("Fifth", null);

        var manager = new SessionManager(registry, 4, new ThreadBoundUi());
        var hosts = new FakeHostFactory();
        var pool = new BrowserEnvironmentPool<FakeEnvironment>(new FakeEnvironmentFactory());
        var workspace = new SessionWorkspace<FakeEnvironment>(new(manager, pool, new LayoutSlots(), hosts, new FakeExitObserver()));
        var activation = new ArrangementActivation<FakeEnvironment>(workspace, library);
        await workspace.StartAsync(first.ProfileId, 1);
        SessionHandle original = manager.Find(first.ProfileId)!;
        SessionArrangement target = Empty with { Sessions = [first, second] };
        ActivationPlan plan = activation.Plan(target);
        Check(plan.Reuse.SequenceEqual([first]) && plan.Start.SequenceEqual([second]) && plan.RequiredCapacity == 2,
            "Planner distinguishes reuse, new browsers and required capacity");

        hosts.Gate(second.ProfileId);
        Task<ActivationResult> pending = activation.ActivateAsync(target, CancellationToken.None, plan);
        ActivationResult overlap = await activation.ActivateAsync(target, CancellationToken.None);
        Check(!overlap.Succeeded && overlap.Problems.Single().Issue == ActivationIssue.Busy &&
            manager.CanStart(second.ProfileId) == SessionStartDecision.AlreadyActive, "Concurrent activation and direct start cannot duplicate a browser");
        hosts.Release(second.ProfileId);
        Check((await pending).Succeeded && workspace.PositionOf(first.ProfileId) == 2 && workspace.PositionOf(second.ProfileId) is null &&
            ReferenceEquals(original, manager.Find(first.ProfileId)) && hosts.Created.Count == 2, "Activation reuses identity and restores placement");
        SessionArrangement snapshot = activation.Capture(LayoutMode.Duo, 2, 1, 2, DuoOrientation.Vertical, ThreeSessionLayout.ThreeRows, 1);
        Check(snapshot.Sessions.SequenceEqual([first, second]) && snapshot.DuoOrientation == DuoOrientation.Vertical,
            "Capture includes assigned and unassigned running browsers with layout settings");
        // A position above 4 selected outside a grid (SOLO showing position 5 since 2.0.1, or QUAD/DUO/THREE after a
        // grid) must still give a savable arrangement; it was invalid and every checkpoint failed.
        SessionArrangement soloFive = activation.Capture(LayoutMode.Solo, 5, 1, 2, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 1);
        SessionArrangement quadSeven = activation.Capture(LayoutMode.Quad, 7, 1, 2, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 1);
        SessionArrangement duoHigh = activation.Capture(LayoutMode.Duo, 6, 6, 2, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 1);
        SessionArrangement duoBoth = activation.Capture(LayoutMode.Duo, 5, 5, 9, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 1);
        SessionArrangement threeHigh = activation.Capture(LayoutMode.Three, 5, 1, 2, DuoOrientation.Horizontal, ThreeSessionLayout.ThreeLargeLeft, 8, 6);
        Check(new[] { soloFive, quadSeven, duoHigh, duoBoth, threeHigh }.All(item => item.IsValid() && item.SchemaVersion == 1) &&
              soloFive is { Layout: LayoutMode.Solo, SelectedPosition: 1 } && quadSeven.SelectedPosition == 1 &&
              duoHigh is { DuoFirst: 1, DuoSecond: 2 } && duoBoth is { DuoFirst: 1, DuoSecond: 2 } &&
              threeHigh is { ThreeLargePosition: 1, ThreeOmittedPosition: null } &&
              snapshot.SelectedPosition == 2 && snapshot is { DuoFirst: 1, DuoSecond: 2 },
            "Capture keeps positions 1-4 as they are and brings a position above 4 outside a grid into range (savable, schema 1)");

        manager.UpdateMaxSessions(1);
        var locked = new ArrangementSession(SavedProfile.LegacyId(2), LibraryRules.BuiltInGameId, 2);
        Check(activation.Plan(Empty with { Sessions = [locked] }).Problems.Any(item => item.Issue == ActivationIssue.Locked),
            "Workspace planning respects FREE legacy profile entitlements");
        Check(activation.Plan(target).Problems.Any(item => item.Issue == ActivationIssue.Capacity) && manager.ActiveCount == 2,
            "Downgrade reports capacity conflict and preserves active sessions, including background");
        manager.UpdateMaxSessions(4);
        library.RemoveProfile(missing.ProfileId, _ => false);
        Check(activation.Plan(Empty with { Sessions = [missing with { GameId = "removed-game" }] }).Problems
            .Single().Issue == ActivationIssue.MissingGame, "Deleted games are distinguished from missing profiles");
        hosts.FailNext(failed.ProfileId);
        ActivationResult partial = await activation.ActivateAsync(Empty with { Sessions = [first, failed, missing] }, CancellationToken.None);
        Check(partial.Applied == 1 && partial.Problems.Any(item => item.Issue == ActivationIssue.MissingProfile) &&
            partial.Problems.Any(item => item.Issue == ActivationIssue.Failed) && manager.ActiveCount == 2 &&
            ReferenceEquals(original, manager.Find(first.ProfileId)), "Missing references and partial attach failure preserve existing sessions");

        await workspace.StartAsync(extra.ProfileId, 4);
        ActivationResult stale = await activation.ActivateAsync(target, CancellationToken.None, plan);
        Check(stale.Stale && ReferenceEquals(original, manager.Find(first.ProfileId)), "A changed plan must be reviewed again");
        Check((await activation.ActivateAsync(target, CancellationToken.None)).Succeeded &&
            manager.IsActive(extra.ProfileId) && workspace.PositionOf(extra.ProfileId) is null,
            "An unrelated browser stays active when its position is cleared");

        using var cancellation = new CancellationTokenSource();
        hosts.Gate(failed.ProfileId);
        Task<ActivationResult> pendingClose = activation.ActivateAsync(Empty with { Sessions = [failed, fifth] }, cancellation.Token);
        // Three active plus two requested conflicts before attaching. Release one before the shutdown-race case.
        Check(!(await pendingClose).Succeeded, "PRO refuses an arrangement requiring five active sessions");
        await workspace.StopAsync(extra.ProfileId);
        pendingClose = activation.ActivateAsync(Empty with { Sessions = [failed, fifth] }, cancellation.Token);
        cancellation.Cancel();
        Task<OrchestratorShutdownReport> closing = workspace.ShutdownAsync();
        hosts.Release(failed.ProfileId);
        Check((await pendingClose).Cancelled && !manager.IsActive(fifth.ProfileId), "Shutdown cancels remaining starts and skips placement");
        await closing;
        Check(manager.ActiveCount == 0 && pool.EnvironmentCount == 0, "Shutdown drains browser claims and leases");
    }

    private static void Presentation()
    {
        var english = new ArrangementText(CultureInfo.GetCultureInfo("en-US"));
        var portuguese = new ArrangementText(CultureInfo.GetCultureInfo("pt-BR"));
        Check(Enum.GetValues<ActivationIssue>().All(issue => english.Problem(issue) != portuguese.Problem(issue)),
            "Every activation issue has English and Brazilian Portuguese text");
        Check(Enum.GetValues<StartupMode>().All(mode => english.Startup(mode) != portuguese.Startup(mode)),
            "Every startup mode has English and Brazilian Portuguese text");
        AssertThrows<InvalidOperationException>(() => new ProbeBrowserBoundary(null));
        AssertThrows<InvalidOperationException>(() => new ProbeBrowserBoundary("https://example.invalid/"));
        var boundary = new ProbeBrowserBoundary("http://127.0.0.1:9326/");
        Check(boundary.Allows("http://127.0.0.1:9326/local") &&
            !boundary.Allows("http://127.0.0.1:9327/") && !boundary.Allows("file:///C:/test") &&
            !boundary.Allows("http://127.0.0.1:9326@example.invalid/"), "Probe allowlist requires the exact loopback origin");
    }

    private static Process Worker(string root, string name)
    {
        string hostPath = Environment.ProcessPath!;
        var start = new ProcessStartInfo(hostPath) { UseShellExecute = false };
        if (string.Equals(Path.GetFileNameWithoutExtension(hostPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        start.ArgumentList.Add("--arrangement-worker");
        start.ArgumentList.Add(root);
        start.ArgumentList.Add(name);
        return Process.Start(start)!;
    }

    internal static int RunWorker(string root, string name)
    {
        var catalog = new ArrangementCatalog(root);
        if (name == "interrupted")
        {
            var restore = new StartupRestoration(catalog);
            restore.Begin(restore.Load().Arrangement!);
            Environment.Exit(17);
        }
        for (int index = 0; index < 8; index++)
            catalog.AddFavorite(new(FavoriteKind.Profile, $"{name}-{index}"));
        return 0;
    }

    private static void AssertThrows<T>(Action action) where T : Exception
    {
        DynamicSessionTests.AssertThrows<T>(action);
        _checks++;
    }

    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException(name);
        _checks++;
    }
}
