using System.Text;
using PokeQuad.Library;
using PokeQuad.Models;
using PokeQuad.Presentation;
using PokeQuad.Resources;
using PokeQuad.Sessions;
using static DynamicSessionTests;

/// <summary>
/// DRIFTR 2.0 Phase 3: the game library (rules, invariants, crash-safe storage, legacy mapping), the session
/// workspace the window uses for every start, the sidebar model and the asynchronous resource sampler.
/// Synthetic data only: every file and folder is under the test root, browsers and environments are fakes, and no
/// WebView2, real profile or network is used. Runs on a dedicated single "UI" thread like the Phase 2 tests.
/// </summary>
static class LibraryWorkspaceTests
{
    public static Task RunAsync(string root)
    {
        SingleThreadContext.Run(() => RunCoreAsync(root));
        return Task.CompletedTask;
    }

    static async Task RunCoreAsync(string root)
    {
        TestUrlRules();
        TestNameAndIdentifierRules(Path.Combine(root, "rules"));
        TestLibraryOperations();
        TestValidationRejectsUnsafeDocuments();
        TestStoreCreatesAndRoundTrips(Path.Combine(root, "store-roundtrip"));
        TestStoreRecoversFromCorruption(Path.Combine(root, "store-corruption"));
        TestStoreNewerSchemaIsReadOnly(Path.Combine(root, "store-newer"));
        await TestStoreInterruptedAndConcurrentWritesAsync(Path.Combine(root, "store-writes"));
        TestStoreRefusesLostUpdatesAcrossProcesses(Path.Combine(root, "store-conflict"));
        TestStoreTransientLockIsNotDamage(Path.Combine(root, "store-locked"));
        TestLegacyMappingLeavesAccountsUntouched(Path.Combine(root, "legacy"));
        TestFreshInstallStartsEmpty(Path.Combine(root, "fresh"));
        TestUpgradeKeepsEveryGame(Path.Combine(root, "upgrade"));
        TestLibraryErrorsAreLocalized();
        TestEmptySidebarModel(Path.Combine(root, "sidebar-empty"));
        await TestWorkspacePositionsAsync(Path.Combine(root, "workspace-positions"));
        await TestWorkspaceFailureAndRetryAsync(Path.Combine(root, "workspace-failure"));
        await TestWorkspaceEntitlementCannotBeBypassedAsync(Path.Combine(root, "workspace-entitlement"));
        await TestWorkspaceRapidStartStopAsync(Path.Combine(root, "workspace-rapid"));
        await TestRepairStyleReplacementAsync(Path.Combine(root, "workspace-repair"));
        await TestFaultedStopDoesNotWaitAsync(Path.Combine(root, "workspace-faulted"));
        await TestSharedGroupStopAsync(Path.Combine(root, "workspace-shared"));
        await TestRemovingProfilesNeverAffectsRunningSessionsAsync(Path.Combine(root, "workspace-remove"));
        TestSidebarStatesNeverClaimProgress();
        await TestSidebarModelAsync(Path.Combine(root, "sidebar"));
        TestResourceSummaryFormatting();
        TestCapacityDetailSeparatesSlotsFromBrowsers();
        await TestResourceMonitorSamplesOffTheUiThreadAsync();
    }

    // ---------------------------------------------------------------- rules

    static void TestUrlRules()
    {
        string[] accepted = ["https://game.example/play", "http://127.0.0.1:8080/index.html", "HTTPS://Game.Example/Path?q=1#top"];
        foreach (string url in accepted)
            Check(LibraryRules.TryNormalizeUrl(url, out string normalized, out _) && normalized.StartsWith("http", StringComparison.Ordinal),
                $"Accepted web address: {url}");
        Check(LibraryRules.TryNormalizeUrl("game.example/play", out string withScheme, out _) && withScheme == "https://game.example/play",
            "An address without a scheme gets https://.");
        Check(LibraryRules.TryNormalizeUrl("localhost:8080/game", out string localhost, out _) && localhost == "https://localhost:8080/game",
            "host:port is read as a host, not as a scheme.");
        string[] rejected =
        [
            "javascript:alert(1)", " JaVaScRiPt:alert(1)", "vbscript:msgbox(1)", "data:text/html,<script>1</script>",
            "file:///C:/Windows/System32/cmd.exe", @"C:\Windows\System32\cmd.exe", @"\\server\share\game.html", "ftp://game.example/",
            "about:blank", "chrome://settings", "edge://settings", "ms-settings:display", "mailto:a@b.example", "shell:startup",
            "https://user:secret@game.example/", "https://", "https:///path", "https://game .example/", "", "   ",
            "https://game.example/" + new string('a', 2100), "https://game.example/\u0000", "http://game.example/\r\nX-Injected: 1"
        ];
        foreach (string url in rejected)
            Check(!LibraryRules.TryNormalizeUrl(url, out _, out string error) && error.Length > 0,
                $"Rejected unsafe or invalid address: {Printable(url)}");
        DynamicSessionTests.AssertThrows<LibraryException>(() => LibraryRules.NormalizeUrlOrThrow("javascript:alert(1)"));
        Check(true, "Normalising an unsafe address throws a library error instead of returning it.");
    }

    static void TestNameAndIdentifierRules(string root)
    {
        Check(LibraryRules.TryNormalizeName("  Main  ", out string trimmed, out _) && trimmed == "Main", "Names are trimmed.");
        Check(LibraryRules.TryNormalizeName("Conta Ação 🎮", out _, out _), "Accents and emoji are allowed in names.");
        foreach (string? bad in new[] { null, "", "   ", new string('x', 41), "Bad\u0007Name", "Line\nBreak", "evil\u202Egnp.exe", "zero\u200Fwidth" })
            Check(!LibraryRules.TryNormalizeName(bad, out _, out string error) && error.Length > 0, $"Rejected name: {Printable(bad ?? "<null>")}");

        Check(LibraryRules.IsValidId("p-0123abcd") && !LibraryRules.IsValidId("..") && !LibraryRules.IsValidId("a/b") &&
              !LibraryRules.IsValidId(@"a\b") && !LibraryRules.IsValidId("Upper") && !LibraryRules.IsValidId("-lead") &&
              !LibraryRules.IsValidId("ab") && !LibraryRules.IsValidId(new string('a', 65)),
            "Ids are 3-64 lowercase letters, digits and hyphens; separators and traversal are impossible.");
        Check(LibraryRules.NewGameId() != LibraryRules.NewGameId() && LibraryRules.IsValidId(LibraryRules.NewProfileId()),
            "New ids are unique and valid.");
        foreach (string key in new[] { "con", "nul", "aux", "prn", "com1", "lpt9", "legacy-1", "..", "a/../b" })
            Check(!LibraryRules.IsValidStorageKey(key, null), $"Storage key refused: {key}");
        Check(LibraryRules.IsValidStorageKey("legacy-2", 2) && !LibraryRules.IsValidStorageKey("legacy-3", 2),
            "A legacy storage key must match its slot.");

        string profiles = Path.Combine(root, "Profiles");
        string folder = LibraryRules.LibraryProfileFolder(profiles, "p-1234");
        Check(folder == Path.GetFullPath(Path.Combine(profiles, "Library", "p-1234")),
            "A library profile folder is Profiles\\Library\\<storage key>, derived from the id, never from the name.");
        foreach (string key in new[] { "..", "../Account1", @"..\Account1", "legacy-1", "con", "Account1" })
        {
            DynamicSessionTests.AssertThrows<LibraryException>(() => LibraryRules.LibraryProfileFolder(profiles, key));
            Check(true, $"Path traversal or collision refused for storage key {key}.");
        }
        Check(!Directory.Exists(profiles), "Computing profile folders creates nothing on disk.");
    }

    static void TestLibraryOperations()
    {
        var library = new GameLibrary(LegacyLibraryMapping.CreateInitial(null));
        Check(library.Games.Count == 1 && library.Games[0].IsBuiltIn && library.Profiles.Count == 4 &&
              library.Profiles.All(profile => profile.LegacySlot is not null),
            "A DRIFTR 1.x library holds the built-in game with the four DRIFTR 1.x accounts.");

        LibraryGame alpha = library.AddGame("Alpha", "https://alpha.example/", 2);
        LibraryGame beta = library.AddGame("Beta", "beta.example/start", 3);
        Check(alpha.Id != beta.Id && beta.StartUrl == "https://beta.example/start" && library.Games.Select(game => game.Order).SequenceEqual([0, 1, 2]),
            "Games get unique ids, normalised addresses and consecutive order.");
        DynamicSessionTests.AssertThrows<LibraryException>(() => library.AddGame("Bad", "javascript:alert(1)"));
        DynamicSessionTests.AssertThrows<LibraryException>(() => library.AddGame(" ", "https://ok.example/"));
        Check(library.Games.Count == 3, "An invalid game is refused and nothing is added.");

        LibraryProfile one = library.AddProfile(alpha.Id, "Alt one");
        LibraryProfile two = library.AddProfile(alpha.Id, "Alt two");
        LibraryProfile three = library.AddProfile(beta.Id, "Beta main");
        Check(one.StorageKey == one.Id && one.StorageKey != two.StorageKey && one.LegacySlot is null,
            "A new account's storage key is its own id: unique and independent of the name.");
        library.RenameProfile(one.Id, "Renamed");
        Check(library.FindProfile(one.Id) is { DisplayName: "Renamed" } renamed && renamed.StorageKey == one.StorageKey,
            "Renaming changes only the display name, never the storage.");
        library.MoveProfile(two.Id, -1);
        Check(library.ProfilesOf(alpha.Id).Select(profile => profile.Id).SequenceEqual([two.Id, one.Id]), "Accounts reorder within their game.");
        library.MoveGame(beta.Id, -1);
        Check(library.Games.Select(game => game.Id).ToArray()[1] == beta.Id, "Games reorder.");
        library.MoveGame(library.Games[0].Id, -5);
        Check(library.Games.Select(game => game.Order).SequenceEqual([0, 1, 2]), "Moving past the ends is harmless.");

        DynamicSessionTests.AssertThrows<LibraryException>(() => library.RemoveProfile(SavedProfile.LegacyId(1), _ => false));
        DynamicSessionTests.AssertThrows<LibraryException>(() => library.RemoveGame(LibraryRules.BuiltInGameId, id => id == SavedProfile.LegacyId(2)));
        Check(library.Profiles.Count == 7 && library.FindGame(LibraryRules.BuiltInGameId) is not null,
            "A DRIFTR 1.x account cannot be removed on its own, nor its game while one of its accounts runs.");
        DynamicSessionTests.AssertThrows<LibraryException>(() => library.RemoveProfile(three.Id, id => id == three.Id));
        DynamicSessionTests.AssertThrows<LibraryException>(() => library.RemoveGame(beta.Id, id => id == three.Id));
        Check(library.FindProfile(three.Id) is not null && library.FindGame(beta.Id) is not null,
            "An account with an open session, or a game with one, cannot be removed.");
        IReadOnlyList<LibraryProfile> removed = library.RemoveGame(alpha.Id, _ => false);
        Check(removed.Count == 2 && library.FindProfile(one.Id) is null && library.Games.Select(game => game.Order).SequenceEqual([0, 1]),
            "Removing a game returns its accounts (so the caller can forget them) and renumbers the rest.");
        DynamicSessionTests.AssertThrows<LibraryException>(() => library.AddProfile(alpha.Id, "Orphan"));
        Check(true, "An account cannot be added to a removed game.");

        library.SetProfileView(three.Id, 9.0, -1);
        Check(library.FindProfile(three.Id) is { Zoom: 1.5, AccentIndex: 3 }, "Zoom and accent are clamped into range.");
        DynamicSessionTests.AssertThrows<LibraryException>(() =>
            library.SetPreferences(new LibraryPreferences(PerformanceMode.Conservative, MemoryBudgetPreset.Gb4, 100)));
        library.SetPreferences(new LibraryPreferences(PerformanceMode.Conservative, MemoryBudgetPreset.Gb4, 6144));
        Check(library.Preferences is { PerformanceMode: PerformanceMode.Conservative, CustomBudgetMb: 6144 },
            "Performance and budget preferences are validated and stored (prepared only: nothing acts on them).");

        IReadOnlyList<LibraryProfile> legacyRemoved = library.RemoveGame(LibraryRules.BuiltInGameId, _ => false);
        Check(legacyRemoved.Count == 4 && legacyRemoved.All(profile => profile.LegacySlot is not null) && library.Games.Count == 1 &&
              library.Profiles.Count == 1 && library.Games[0].Id == beta.Id,
            "2.1.1: the built-in game is the user's to remove; its four 1.x accounts leave the library with it (browser data is not touched).");
        Check(LibraryPreferences.Default is { PerformanceMode: PerformanceMode.Balanced, MemoryBudget: MemoryBudgetPreset.Automatic },
            "The default preference is Balanced with an Automatic budget.");
    }

    static void TestValidationRejectsUnsafeDocuments()
    {
        GameLibrarySnapshot good = new GameLibrary(LegacyLibraryMapping.CreateInitial(null)).ToSnapshot();
        var game = new LibraryGame("g-alpha", "Alpha", "https://alpha.example/", 1, 1, false);
        var profile = new LibraryProfile("p-alpha", "g-alpha", "Alpha 1", "p-alpha", 0, null, null, 1.0, 0);
        GameLibrary.Validate(good with { Games = [.. good.Games, game], Profiles = [.. good.Profiles, profile] });
        Check(true, "A well-formed library validates.");

        (string Name, GameLibrarySnapshot Snapshot)[] cases =
        [
            ("duplicate game id", good with { Games = [.. good.Games, game, game] }),
            ("duplicate profile id", good with { Games = [.. good.Games, game], Profiles = [.. good.Profiles, profile, profile with { StorageKey = "p-other" }] }),
            ("storage collision", good with { Games = [.. good.Games, game], Profiles = [.. good.Profiles, profile, profile with { Id = "p-beta" }] }),
            ("storage collision by case", good with { Games = [.. good.Games, game], Profiles = [.. good.Profiles, profile, profile with { Id = "p-beta", StorageKey = "P-ALPHA" }] }),
            ("traversal storage key", good with { Games = [.. good.Games, game], Profiles = [.. good.Profiles, profile with { StorageKey = "..\\Account1" }] }),
            ("profile sharing a legacy folder", good with { Games = [.. good.Games, game], Profiles = [.. good.Profiles, profile with { StorageKey = "legacy-1" }] }),
            ("orphan profile", good with { Profiles = [.. good.Profiles, profile] }),
            ("dangerous address", good with { Games = [.. good.Games, game with { StartUrl = "javascript:alert(1)" }] }),
            ("local file address", good with { Games = [.. good.Games, game with { StartUrl = "file:///C:/x.html" }] }),
            ("user game without address", good with { Games = [.. good.Games, game with { StartUrl = null }] }),
            ("legacy accounts without the built-in game", good with { Games = good.Games.Where(item => !item.IsBuiltIn).ToArray() }),
            ("a user game marked built in", good with { Games = [.. good.Games, game with { IsBuiltIn = true }] }),
            ("legacy slot mismatch", good with { Profiles = good.Profiles.Select(item => item.LegacySlot == 2 ? item with { LegacySlot = 3 } : item).ToArray() }),
            ("legacy account moved to another game", good with { Games = [.. good.Games, game], Profiles = good.Profiles.Select(item => item.LegacySlot == 1 ? item with { GameId = "g-alpha" } : item).ToArray() }),
            ("fake legacy id", good with { Games = [.. good.Games, game], Profiles = [.. good.Profiles, profile with { Id = "legacy-account-9" }] }),
            ("control character in name", good with { Games = [.. good.Games, game with { DisplayName = "A\u0001" }] }),
            ("NaN zoom", good with { Games = [.. good.Games, game], Profiles = [.. good.Profiles, profile with { Zoom = double.NaN }] }),
            ("null preferences", good with { Preferences = null! })
        ];
        foreach ((string name, GameLibrarySnapshot snapshot) in cases)
        {
            bool refused = false;
            try { GameLibrary.Validate(snapshot); }
            catch (LibraryException exception) { refused = exception.Code == LibraryErrorCode.InvalidDocument; }
            Check(refused, $"Validation refuses a library with a {name}.");
        }
    }

    // ---------------------------------------------------------------- storage

    static GameLibraryStore NewStore(string directory) => new(directory, () => new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));

    static LibraryLoadResult LoadLegacy(GameLibraryStore store, AppSettings? settings = null) =>
        store.Load(() => LegacyLibraryMapping.CreateInitial(settings), snapshot => LegacyLibraryMapping.EnsureCompatible(snapshot, settings));

    static string Canonical(GameLibrarySnapshot snapshot) => GameLibraryStore.Serialize(snapshot, DateTimeOffset.UnixEpoch);

    static void TestStoreCreatesAndRoundTrips(string root)
    {
        GameLibraryStore store = NewStore(root);
        LibraryLoadResult created = LoadLegacy(store);
        Check(created.Status == LibraryLoadStatus.Created && created.CanSave && File.Exists(store.FilePath),
            "A missing library is created from the 1.x accounts and saved.");
        var library = new GameLibrary(created.Snapshot);
        LibraryGame game = library.AddGame("Alpha", "https://alpha.example/");
        library.AddProfile(game.Id, "Alpha 1");
        store.SaveNow(library.ToSnapshot());
        LibraryLoadResult loaded = LoadLegacy(NewStore(root));
        Check(loaded.Status == LibraryLoadStatus.Loaded && Canonical(loaded.Snapshot) == Canonical(library.ToSnapshot()),
            "A saved library loads back identically.");
        string text = File.ReadAllText(store.FilePath);
        Check(text.Contains("\"format\": \"driftr-game-library\"") && text.Contains("\"schemaVersion\": 1") && text.Contains("\"sha256\""),
            "The file is versioned and checksummed.");
        string lower = text.ToLowerInvariant();
        Check(!lower.Contains("password") && !lower.Contains("token") && !lower.Contains("cookie") && !lower.Contains("email"),
            "The library file holds no passwords, tokens, cookies or e-mail addresses.");
        Check(File.Exists(store.BackupPath) && Directory.GetFiles(root, "*.tmp").Length == 0,
            "Each save keeps the previous file as a backup and leaves no temporary file.");
    }

    static void TestStoreRecoversFromCorruption(string root)
    {
        GameLibraryStore store = NewStore(root);
        var library = new GameLibrary(LoadLegacy(store).Snapshot);
        LibraryGame game = library.AddGame("Kept", "https://kept.example/");
        store.SaveNow(library.ToSnapshot());
        library.AddProfile(game.Id, "Second save");
        store.SaveNow(library.ToSnapshot());

        string damaged = "{ this is not json";
        File.WriteAllText(store.FilePath, damaged);
        LibraryLoadResult recovered = LoadLegacy(NewStore(root));
        Check(recovered.Status == LibraryLoadStatus.RecoveredFromBackup && recovered.Snapshot.Games.Any(item => item.DisplayName == "Kept"),
            "A damaged library is replaced by its last good backup.");
        Check(recovered.PreservedFiles.Count == 1 && File.ReadAllText(recovered.PreservedFiles[0]) == damaged,
            "The damaged file is kept aside, byte for byte, never deleted.");

        // An edit that breaks the checksum is treated as damage, not trusted.
        string valid = File.ReadAllText(store.FilePath);
        File.WriteAllText(store.FilePath, valid.Replace("\"Kept\"", "\"Edited\""));
        LibraryLoadResult checksum = LoadLegacy(NewStore(root));
        Check(checksum.Status == LibraryLoadStatus.RecoveredFromBackup && checksum.Problem!.Contains("checksum"),
            "A file whose checksum does not match is not trusted.");

        // Duplicate ids or a traversal storage key inside an otherwise valid envelope are refused too.
        GameLibrarySnapshot snapshot = new GameLibrary(LoadLegacy(NewStore(root)).Snapshot).ToSnapshot();
        var evil = new LibraryProfile("p-evil", LibraryRules.BuiltInGameId, "Evil", "..\\..\\Windows", 9, null, null, 1, 0);
        File.WriteAllText(store.FilePath, RawEnvelope(snapshot with { Profiles = [.. snapshot.Profiles, evil] }));
        File.WriteAllText(store.BackupPath, RawEnvelope(snapshot with { Profiles = [.. snapshot.Profiles, snapshot.Profiles[0]] }));
        LibraryLoadResult rebuilt = LoadLegacy(NewStore(root));
        Check(rebuilt.Status == LibraryLoadStatus.RebuiltAfterDamage && rebuilt.PreservedFiles.Count == 2 &&
              rebuilt.Snapshot.Profiles.All(profile => profile.StorageKey != evil.StorageKey) && rebuilt.Snapshot.Profiles.Count == 4,
            "When file and backup are both invalid (traversal key, duplicate id), both are kept aside and the 1.x accounts are rebuilt.");
        Check(Directory.GetFiles(root, "library.damaged*.json").Length >= 3, "Every set-aside file is still on disk.");

        File.WriteAllBytes(store.FilePath, [0xEF, 0xBB, 0xBF, 0x00, 0xFF, 0xFE]);
        File.Delete(store.BackupPath);
        Check(LoadLegacy(NewStore(root)).Status == LibraryLoadStatus.RebuiltAfterDamage, "Binary garbage is handled like any damage.");
        File.WriteAllText(store.FilePath, new string('[', 5000) + new string(']', 5000));
        Check(LoadLegacy(NewStore(root)).Status is LibraryLoadStatus.RecoveredFromBackup or LibraryLoadStatus.RebuiltAfterDamage,
            "Deeply nested JSON is refused without a crash.");
    }

    // A correctly checksummed envelope around any content (to test validation behind the checksum).
    static string RawEnvelope(GameLibrarySnapshot snapshot) => GameLibraryStore.Serialize(snapshot, DateTimeOffset.UnixEpoch);

    static void TestStoreNewerSchemaIsReadOnly(string root)
    {
        Directory.CreateDirectory(root);
        GameLibraryStore store = NewStore(root);
        string future = "{\"format\":\"driftr-game-library\",\"schemaVersion\":99,\"sha256\":\"x\",\"library\":{\"future\":true}}";
        File.WriteAllText(store.FilePath, future);
        LibraryLoadResult result = LoadLegacy(store);
        Check(result.Status == LibraryLoadStatus.NewerVersion && !result.CanSave && !store.CanSave && result.Snapshot.Profiles.Count == 4,
            "A library from a newer DRIFTR is used read-only (the 1.x accounts still work).");
        DynamicSessionTests.AssertThrows<InvalidOperationException>(() => store.SaveNow(result.Snapshot));
        Check(File.ReadAllText(store.FilePath) == future, "A newer library file is never overwritten.");
    }

    static async Task TestStoreInterruptedAndConcurrentWritesAsync(string root)
    {
        GameLibraryStore store = NewStore(root);
        var library = new GameLibrary(LoadLegacy(store).Snapshot);
        library.AddGame("Before", "https://before.example/");
        store.SaveNow(library.ToSnapshot());
        string before = File.ReadAllText(store.FilePath);

        library.AddGame("Interrupted", "https://interrupted.example/");
        store.BeforeSwap = _ => throw new IOException("synthetic power loss before the swap");
        DynamicSessionTests.AssertThrows<IOException>(() => store.SaveNow(library.ToSnapshot()));
        store.BeforeSwap = null;
        Check(File.ReadAllText(store.FilePath) == before, "A write interrupted before the swap leaves the previous file intact.");
        File.WriteAllText(Path.Combine(root, "library.json.deadbeef.tmp"), "{ torn");
        LibraryLoadResult afterCrash = LoadLegacy(NewStore(root));
        Check(afterCrash.Status == LibraryLoadStatus.Loaded && afterCrash.Snapshot.Games.All(game => game.DisplayName != "Interrupted") &&
              Directory.GetFiles(root, "*.tmp").Length == 0,
            "After a crash the last complete library loads and stale temporary files are cleaned up.");

        var snapshots = new List<GameLibrarySnapshot>();
        for (int index = 0; index < 25; index++)
        {
            library.AddGame($"Concurrent {index}", $"https://c{index}.example/");
            snapshots.Add(library.ToSnapshot());
        }
        await Task.WhenAll(snapshots.Select(snapshot => Task.Run(() => store.SaveAsync(snapshot))));
        await store.SaveAsync(snapshots[^1]);
        LibraryLoadResult final = LoadLegacy(NewStore(root));
        Check(final.Status == LibraryLoadStatus.Loaded && Canonical(final.Snapshot) == Canonical(snapshots[^1]),
            "Concurrent saves are serialised; the file is always complete and the newest snapshot wins.");
        Check(!File.Exists(Path.Combine(root, "library.lock")), "The cross-process lock file is removed after each save.");
    }

    // Two DRIFTR processes (two store instances) on one data folder, each with its own in-memory snapshot.
    static void TestStoreRefusesLostUpdatesAcrossProcesses(string root)
    {
        GameLibraryStore first = NewStore(root);
        GameLibraryStore second = NewStore(root);
        var a = new GameLibrary(LoadLegacy(first).Snapshot);
        var b = new GameLibrary(LoadLegacy(second).Snapshot);
        a.AddGame("Added in window A", "https://a.example/");
        first.SaveNow(a.ToSnapshot());
        string afterA = File.ReadAllText(first.FilePath);
        b.AddGame("Added in window B", "https://b.example/");
        DynamicSessionTests.AssertThrows<LibraryConflictException>(() => second.SaveNow(b.ToSnapshot()));
        Check(File.ReadAllText(first.FilePath) == afterA,
            "A stale snapshot from another process never overwrites newer changes (the second save is refused).");
        bool asyncRefused = false;
        try { second.SaveAsync(b.ToSnapshot()).GetAwaiter().GetResult(); }
        catch (LibraryConflictException) { asyncRefused = true; }
        Check(asyncRefused && File.ReadAllText(first.FilePath) == afterA, "Asynchronous saves are refused the same way.");

        a.AddGame("Second change in A", "https://a2.example/");
        first.SaveNow(a.ToSnapshot());
        Check(LoadLegacy(NewStore(root)).Snapshot.Games.Count(game => game.DisplayName.StartsWith("Added in window A") ||
                                                                       game.DisplayName == "Second change in A") == 2,
            "The process that saved last keeps saving: its own writes are not conflicts.");

        LibraryLoadResult reloaded = LoadLegacy(second);
        var b2 = new GameLibrary(reloaded.Snapshot);
        b2.AddGame("Added in window B after reload", "https://b2.example/");
        second.SaveNow(b2.ToSnapshot());
        GameLibrarySnapshot final = LoadLegacy(NewStore(root)).Snapshot;
        Check(final.Games.Any(game => game.DisplayName == "Second change in A") &&
              final.Games.Any(game => game.DisplayName == "Added in window B after reload") &&
              final.Games.All(game => game.DisplayName != "Added in window B"),
            "After reloading, the other process saves on top of the latest library; nothing is lost.");

        File.Delete(first.FilePath);
        File.Delete(first.BackupPath);
        var c = new GameLibrary(LoadLegacy(NewStore(root)).Snapshot);
        DynamicSessionTests.AssertThrows<LibraryConflictException>(() => first.SaveNow(a.ToSnapshot()));
        Check(Canonical(LoadLegacy(NewStore(root)).Snapshot) == Canonical(c.ToSnapshot()),
            "A library recreated by another process after this one loaded is not overwritten either.");
    }

    // A sharing violation while loading is not damage: nothing is set aside or rewritten, and the caller is told.
    static void TestStoreTransientLockIsNotDamage(string root)
    {
        GameLibraryStore store = NewStore(root);
        var library = new GameLibrary(LoadLegacy(store).Snapshot);
        library.AddGame("Locked", "https://locked.example/");
        store.SaveNow(library.ToSnapshot());
        string before = File.ReadAllText(store.FilePath);
        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            DynamicSessionTests.AssertThrows<IOException>(() => LoadLegacy(NewStore(root)));
        }
        Check(File.ReadAllText(store.FilePath) == before && Directory.GetFiles(root, "library.damaged*").Length == 0,
            "A library file locked by another program is reported as unavailable, never set aside as damaged.");
        Check(LoadLegacy(NewStore(root)).Status == LibraryLoadStatus.Loaded, "Once the lock is gone the library loads normally.");
    }

    // ---------------------------------------------------------------- legacy

    static void TestLegacyMappingLeavesAccountsUntouched(string root)
    {
        string profiles = Path.Combine(root, "Profiles");
        string Folder(int slot) => Path.Combine(profiles, $"Account{slot}");
        var markers = new Dictionary<string, (string Content, DateTime Written)>();
        for (int slot = 1; slot <= 4; slot++)
        {
            string marker = Path.Combine(Folder(slot), "Default", "Cookies-synthetic");
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            File.WriteAllText(marker, $"synthetic cookie store {slot}");
            File.SetLastWriteTimeUtc(marker, new DateTime(2026, 9, 24, 1, 33, slot, DateTimeKind.Utc));
            markers[marker] = (File.ReadAllText(marker), File.GetLastWriteTimeUtc(marker));
        }
        DateTime[] folderTimes = Enumerable.Range(1, 4).Select(slot => Directory.GetLastWriteTimeUtc(Folder(slot))).ToArray();

        var settings = new AppSettings
        {
            AccountNames = ["Main", "Alt", "  ", "Farm"],
            AccountZoomLevels = [1.2, 0.8, 1.0, 7.0],
            AccountAccentIndexes = [3, 2, 1, 0]
        };
        GameLibraryStore store = NewStore(Path.Combine(root, "AppData"));
        LibraryLoadResult result = LoadLegacy(store, settings);
        var library = new GameLibrary(result.Snapshot);
        LibraryProfile[] legacy = library.Profiles.Where(profile => profile.LegacySlot is not null).OrderBy(profile => profile.LegacySlot).ToArray();
        Check(legacy.Select(profile => profile.DisplayName).SequenceEqual(["Main", "Alt", "Account 3", "Farm"]) &&
              legacy[0].Zoom == 1.2 && legacy[3].Zoom == 1.5 && legacy[0].AccentIndex == 3,
            "DRIFTR 1.x names, zoom and accents come from settings.json (blank names fall back to \"Account N\").");
        Check(legacy.Select(profile => profile.StorageKey).SequenceEqual(["legacy-1", "legacy-2", "legacy-3", "legacy-4"]) &&
              legacy.Select(profile => profile.Id).SequenceEqual(Enumerable.Range(1, 4).Select(SavedProfile.LegacyId)),
            "The 1.x accounts keep their ids and storage identities.");
        SavedProfile[] saved = legacy.Select(profile => LegacyLibraryMapping.ToSavedProfile(profile, profiles, Folder)).ToArray();
        Check(saved.Select(profile => profile.Storage.UserDataFolder).SequenceEqual(Enumerable.Range(1, 4).Select(Folder)),
            "Each 1.x account still uses its exact Profiles\\AccountN folder.");

        LibraryGame game = library.AddGame("Alpha", "https://alpha.example/");
        LibraryProfile added = library.AddProfile(game.Id, "Account1");
        SavedProfile addedSaved = LegacyLibraryMapping.ToSavedProfile(added, profiles, Folder);
        Check(addedSaved.Storage.UserDataFolder == Path.Combine(Path.GetFullPath(profiles), "Library", added.StorageKey) &&
              saved.All(profile => profile.Storage.StorageIdentity != addedSaved.Storage.StorageIdentity),
            "A new account named \"Account1\" still gets its own Profiles\\Library folder: names never choose storage.");
        ProfileRegistry registry = ProfileRegistry.CreateLegacy(Folder);
        registry.Add(addedSaved);
        DynamicSessionTests.AssertThrows<InvalidOperationException>(() => registry.Add(addedSaved with { Id = "p-copy" }));
        Check(true, "The session registry refuses a second profile on the same storage.");

        store.SaveNow(library.ToSnapshot());
        GameLibrarySnapshot reloaded = LoadLegacy(NewStore(Path.Combine(root, "AppData")), settings).Snapshot;
        Check(ReferenceEquals(LegacyLibraryMapping.EnsureCompatible(reloaded, settings), reloaded),
            "An up-to-date library is returned unchanged (no rewrite on every start).");
        GameLibrarySnapshot missingOne = reloaded with { Profiles = reloaded.Profiles.Where(profile => profile.LegacySlot != 3).ToArray() };
        GameLibrarySnapshot repaired = LegacyLibraryMapping.EnsureCompatible(missingOne, settings);
        Check(repaired.Profiles.Count(profile => profile.LegacySlot is not null) == 4 &&
              repaired.Profiles.Any(profile => profile.Id == added.Id && profile.DisplayName == "Account1"),
            "A missing 1.x account is added back; nothing else is changed or removed.");

        bool untouched = markers.All(item => File.Exists(item.Key) && File.ReadAllText(item.Key) == item.Value.Content &&
                                             File.GetLastWriteTimeUtc(item.Key) == item.Value.Written) &&
                         Enumerable.Range(1, 4).All(slot => Directory.GetLastWriteTimeUtc(Folder(slot)) == folderTimes[slot - 1]) &&
                         Directory.GetDirectories(profiles).Select(Path.GetFileName).Order().SequenceEqual(["Account1", "Account2", "Account3", "Account4"]);
        Check(untouched, "Loading, mapping and saving the library never creates, moves, renames or writes inside the AccountN folders.");
    }

    // ---------------------------------------------------------------- 2.1.1: game-agnostic first launch

    static LibraryLoadResult LoadFresh(GameLibraryStore store, string profilesRoot) =>
        store.Load(() => LegacyLibraryMapping.CreateInitial(null,
                LegacyLibraryMapping.HasLegacyBrowserData(slot => Path.Combine(profilesRoot, $"Account{slot}"))),
            snapshot => LegacyLibraryMapping.EnsureCompatible(snapshot, null));

    static bool IsValid(GameLibrarySnapshot snapshot)
    {
        try { GameLibrary.Validate(snapshot); return true; }
        catch (LibraryException) { return false; }
    }

    static string LibraryFileText(string appData) => File.ReadAllText(NewStore(appData).FilePath);

    static void TestFreshInstallStartsEmpty(string root)
    {
        string profiles = Path.Combine(root, "Profiles");
        Check(!LegacyLibraryMapping.HasLegacyBrowserData(slot => Path.Combine(profiles, $"Account{slot}")) && !Directory.Exists(profiles),
            "Without 1.x account folders there is no legacy browser data, and checking creates nothing.");

        GameLibrarySnapshot empty = LegacyLibraryMapping.CreateInitial(null, hasLegacyBrowserData: false);
        Check(empty.Games.Count == 0 && empty.Profiles.Count == 0 && IsValid(empty),
            "A genuinely fresh installation starts with an empty, valid game library.");
        Check(ReferenceEquals(LegacyLibraryMapping.EnsureCompatible(empty, null), empty),
            "An empty library is never given the legacy default game back.");
        Check(GameLibraryStore.SchemaVersionFor(empty) == GameLibraryStore.CurrentSchemaVersion &&
              GameLibraryStore.SchemaVersionFor(LegacyLibraryMapping.CreateInitial(null)) == GameLibraryStore.BuiltInCompatibleSchemaVersion,
            "A library without the built-in game is schema 2; one with it stays schema 1 (readable by DRIFTR 2.0-2.1.0).");

        string appData = Path.Combine(root, "AppData");
        LibraryLoadResult created = LoadFresh(NewStore(appData), profiles);
        Check(created.Status == LibraryLoadStatus.Created && created.CanSave && created.Snapshot.Games.Count == 0 &&
              LibraryFileText(appData).Contains("\"schemaVersion\": 2"),
            "Fresh install: library.json is created empty (schema 2).");
        LibraryLoadResult restarted = LoadFresh(NewStore(appData), profiles);
        Check(restarted.Status == LibraryLoadStatus.Loaded && restarted.Snapshot.Games.Count == 0 && restarted.Snapshot.Profiles.Count == 0,
            "Restarting with an intentionally empty library keeps it empty.");

        // First game and first account, then a restart.
        var library = new GameLibrary(restarted.Snapshot);
        LibraryGame first = library.AddGame("My Game", "https://my-game.example/play");
        LibraryProfile account = library.AddProfile(first.Id, "Main");
        Check(account.LegacySlot is null && account.StorageKey != "legacy-1" && IsValid(library.ToSnapshot()),
            "The first account of a user game gets its own library storage, never a 1.x slot.");
        NewStore(appData).SaveNow(library.ToSnapshot());
        GameLibrarySnapshot reloaded = LoadFresh(NewStore(appData), profiles).Snapshot;
        Check(Canonical(reloaded) == Canonical(library.ToSnapshot()) && reloaded.Games.Single().Id == first.Id &&
              reloaded.Games.Single().StartUrl == "https://my-game.example/play",
            "The first game and account survive a restart with the same stable ids and address.");

        // Editing keeps identity; several games; deleting every game.
        library = new GameLibrary(reloaded);
        library.UpdateGame(first.Id, "Renamed Game", "https://renamed.example/", first.ColorIndex);
        LibraryGame second = library.AddGame("Second", "https://second.example/");
        library.AddProfile(second.Id, "Alt");
        NewStore(appData).SaveNow(library.ToSnapshot());
        reloaded = LoadFresh(NewStore(appData), profiles).Snapshot;
        LibraryGame renamed = reloaded.Games.Single(game => game.Id == first.Id);
        Check(renamed.DisplayName == "Renamed Game" && renamed.StartUrl == "https://renamed.example/" &&
              reloaded.Profiles.Any(profile => profile.Id == account.Id && profile.GameId == first.Id && profile.StorageKey == account.StorageKey) &&
              reloaded.Games.Count == 2,
            "Editing a game's name and address keeps its id and its accounts' storage; several games reload together.");

        library = new GameLibrary(reloaded);
        foreach (LibraryGame game in library.Games.ToArray()) library.RemoveGame(game.Id, _ => false);
        NewStore(appData).SaveNow(library.ToSnapshot());
        reloaded = LoadFresh(NewStore(appData), profiles).Snapshot;
        Check(reloaded.Games.Count == 0 && reloaded.Profiles.Count == 0,
            "Deleting every game leaves an empty library after restart; nothing is recreated.");

        // A damaged file without a backup is rebuilt empty, not as the legacy game.
        GameLibraryStore store = NewStore(appData);
        File.WriteAllText(store.FilePath, "{ damaged");
        if (File.Exists(store.BackupPath)) File.Delete(store.BackupPath);
        LibraryLoadResult rebuilt = LoadFresh(NewStore(appData), profiles);
        Check(rebuilt.Status == LibraryLoadStatus.RebuiltAfterDamage && rebuilt.Snapshot.Games.Count == 0 && rebuilt.PreservedFiles.Count == 1,
            "A damaged library on a fresh install is set aside and rebuilt empty (no legacy game).");
        Check(!Directory.Exists(profiles), "None of this creates 1.x account folders.");
        Check(!File.Exists(NewStore(appData).CompatibilityBackupPath),
            "A library that was never schema 1 gets no compatibility backup.");
    }

    static void TestUpgradeKeepsEveryGame(string root)
    {
        // Upgrading from DRIFTR 1.x: the AccountN folders exist, so the 1.x accounts are mapped as before.
        string profiles = Path.Combine(root, "Profiles");
        Directory.CreateDirectory(Path.Combine(profiles, "Account2"));
        Check(LegacyLibraryMapping.HasLegacyBrowserData(slot => Path.Combine(profiles, $"Account{slot}")),
            "Any 1.x account folder counts as existing browser data.");
        string appData = Path.Combine(root, "AppData");
        LibraryLoadResult fromOneX = LoadFresh(NewStore(appData), profiles);
        Check(fromOneX.Snapshot.Games.Single().Id == LibraryRules.BuiltInGameId && fromOneX.Snapshot.Profiles.Count == 4 &&
              fromOneX.Snapshot.Profiles.All(profile => profile.LegacySlot is not null) &&
              LibraryFileText(appData).Contains("\"schemaVersion\": 1"),
            "Upgrade from 1.x: the built-in game and its four accounts are kept, in a schema 1 file.");

        // Upgrading from DRIFTR 2.x: an existing schema 1 library (built-in game, user games) loads unchanged.
        var library = new GameLibrary(fromOneX.Snapshot);
        library.UpdateGame(LibraryRules.BuiltInGameId, "Main game", null, 2);
        LibraryGame user = library.AddGame("User", "https://user.example/");
        LibraryProfile userProfile = library.AddProfile(user.Id, "U1");
        NewStore(appData).SaveNow(library.ToSnapshot());
        string before = LibraryFileText(appData);
        LibraryLoadResult upgraded = LoadFresh(NewStore(appData), profiles);
        Check(upgraded.Status == LibraryLoadStatus.Loaded && Canonical(upgraded.Snapshot) == Canonical(library.ToSnapshot()) &&
              LibraryFileText(appData) == before,
            "Upgrade from 2.x: every game, account, colour and Main game setting loads unchanged and the file is not rewritten.");

        // Removing the built-in game is allowed, removes only its accounts and is never undone.
        library = new GameLibrary(upgraded.Snapshot);
        library.RemoveGame(LibraryRules.BuiltInGameId, _ => false);
        Check(library.Games.Single().Id == user.Id && library.Profiles.Single().Id == userProfile.Id && IsValid(library.ToSnapshot()),
            "Removing Main game removes its 1.x accounts and keeps every other game and account.");
        string compatibilityBackup = NewStore(appData).CompatibilityBackupPath;
        Check(!File.Exists(compatibilityBackup), "No compatibility backup exists while the library is schema 1.");
        NewStore(appData).SaveNow(library.ToSnapshot());
        Check(File.Exists(compatibilityBackup) && File.ReadAllText(compatibilityBackup) == before &&
              GameLibraryStore.Parse(before, out _).Games.Any(game => game.IsBuiltIn),
            "The first schema 2 save keeps the previous schema 1 library, byte for byte, as library.schema1-backup.json.");
        GameLibrarySnapshot after = LoadFresh(NewStore(appData), profiles).Snapshot;
        Check(after.Games.All(game => game.Id != LibraryRules.BuiltInGameId) && after.Profiles.All(profile => profile.LegacySlot is null) &&
              LibraryFileText(appData).Contains("\"schemaVersion\": 2"),
            "A removed Main game stays removed after restart, even though 1.x folders still exist.");
        Check(Directory.Exists(Path.Combine(profiles, "Account2")), "Removing Main game never deletes 1.x browser data.");
        library = new GameLibrary(after);
        library.RenameGame(user.Id, "User renamed");
        NewStore(appData).SaveNow(library.ToSnapshot());
        Check(File.ReadAllText(compatibilityBackup) == before && LoadFresh(NewStore(appData), profiles).Snapshot.Games.All(game => !game.IsBuiltIn),
            "Later saves never overwrite the compatibility backup, and DRIFTR never reads it back (Main game stays removed).");
        // Recovery path for a downgrade: with DRIFTR closed, the backup restored as library.json is read normally.
        string restoredRoot = Path.Combine(root, "Restored");
        Directory.CreateDirectory(restoredRoot);
        File.Copy(compatibilityBackup, NewStore(restoredRoot).FilePath);
        LibraryLoadResult restored = LoadFresh(NewStore(restoredRoot), profiles);
        Check(restored.Status == LibraryLoadStatus.Loaded && restored.Snapshot.Games.Any(game => game.IsBuiltIn) && restored.Snapshot.Profiles.Count == 5,
            "Restoring the compatibility backup by hand gives back the earlier library intact (checksum valid).");

        // The session registry only removes a 1.x profile when explicitly asked to.
        ProfileRegistry registry = ProfileRegistry.CreateLegacy(slot => Path.Combine(profiles, $"Account{slot}"));
        DynamicSessionTests.AssertThrows<InvalidOperationException>(() => registry.Remove(SavedProfile.LegacyId(1)));
        Check(registry.Remove(SavedProfile.LegacyId(1), includingLegacy: true) && registry.Find(SavedProfile.LegacyId(1)) is null,
            "A 1.x profile leaves the session registry only when its game was removed from the library.");
    }

    static void TestLibraryErrorsAreLocalized()
    {
        UiLanguage original = UiText.Instance.Language;
        try
        {
            string[] names = ["", new string('x', LibraryRules.MaxNameLength + 1), "bad\u0001name"];
            string[] urls = ["", "https://a b.example/", "https://[bad", "ftp://files.example/", "javascript:alert(1)", "https://user:pw@x.example/",
                             "https://" + new string('a', 5000) + ".example/", "https://"];
            var messages = new List<string>();
            foreach (string name in names)
                if (!LibraryRules.TryNormalizeName(name, out _, out string error)) messages.Add(error);
            foreach (string url in urls)
                if (!LibraryRules.TryNormalizeUrl(url, out _, out string error)) messages.Add(error);
            Check(messages.Count == names.Length + urls.Length, "Every invalid name and address is refused.");
            UiText.Instance.Language = UiLanguage.Portuguese;
            string[] untranslated = messages.Where(message => LibraryText.Error(message) == message).Distinct().ToArray();
            Check(untranslated.Length == 0, "Every game and account validation error has Portuguese text" +
                                            (untranslated.Length == 0 ? "." : ": missing " + string.Join(" | ", untranslated)));
            UiText.Instance.Language = UiLanguage.English;
            Check(messages.All(message => LibraryText.Error(message) == message), "In English the validation text is unchanged.");
            Check(UiText.Get("welcome.addGame", UiLanguage.English) != UiText.Get("welcome.addGame", UiLanguage.Portuguese) &&
                  UiText.Get("welcome.account.title", UiLanguage.English) != UiText.Get("welcome.account.title", UiLanguage.Portuguese),
                "The first-launch welcome is bilingual.");
            string[] gameSpecific = UiText.Keys.Where(key =>
            {
                string both = UiText.Get(key, UiLanguage.English) + " " + UiText.Get(key, UiLanguage.Portuguese);
                return both.Contains("idleworld", StringComparison.OrdinalIgnoreCase) || both.Contains("Poke", StringComparison.OrdinalIgnoreCase) ||
                       both.Contains("Pokémon", StringComparison.OrdinalIgnoreCase);
            }).ToArray();
            Check(gameSpecific.Length == 0, "No interface text names a specific game" +
                                            (gameSpecific.Length == 0 ? "." : ": " + string.Join(", ", gameSpecific)));
        }
        finally
        {
            UiText.Instance.Language = original;
        }
    }

    static void TestEmptySidebarModel(string root)
    {
        ProfileRegistry registry = ProfileRegistry.CreateLegacy(slot => Path.Combine(root, $"Account{slot}"));
        for (int slot = 1; slot <= ProfileRegistry.LegacySlotCount; slot++) registry.Remove(SavedProfile.LegacyId(slot), includingLegacy: true);
        var model = new SidebarModel();
        var sessions = new SessionManager(registry, SessionCapacity.FromEntitlement(1), new ThreadBoundUi());
        var orchestrator = new SessionOrchestrator<FakeEnvironment>(sessions, new BrowserEnvironmentPool<FakeEnvironment>(new FakeEnvironmentFactory()),
            new LayoutSlots(), new FakeHostFactory(), new FakeExitObserver());
        var workspace = new SessionWorkspace<FakeEnvironment>(orchestrator);
        var library = new GameLibrary(LegacyLibraryMapping.Empty);
        model.Refresh(library, View(sessions, workspace));
        Check(!model.HasGames && model.Rows.Count == 0 && registry.Profiles.Count == 0,
            "An empty library shows no rows (the first-game invitation instead) and registers no 1.x profile.");

        LibraryGame game = library.AddGame("First", "https://first.example/");
        LibraryProfile profile = library.AddProfile(game.Id, "Account");
        registry.Add(LegacyLibraryMapping.ToSavedProfile(profile, Path.Combine(root, "Profiles"), slot => Path.Combine(root, $"Account{slot}")));
        model.Refresh(library, View(sessions, workspace));
        Check(model.HasGames && model.Rows.Count == 2 && model.Rows.OfType<SidebarAccountRow>().Single().CanStart,
            "After the first game and account, that account can be started on FREE (one session).");
    }

    // ---------------------------------------------------------------- workspace

    static SessionWorkspace<FakeEnvironment> Workspace(Harness harness) => new(harness.Orchestrator);

    static async Task TestWorkspacePositionsAsync(string root)
    {
        Harness h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 6);
        SessionWorkspace<FakeEnvironment> w = Workspace(h);
        int changes = 0;
        w.Changed += (_, _) => changes++;
        h.Hosts.Gate(h.Ids[0]);
        Task<SessionOperationResult> starting = w.StartAsync(h.Ids[0], 2);
        Check(w.ProfileAt(2) == h.Ids[0] && w.IsReserved(h.Ids[0]) && h.Orchestrator.Slots[1] is null && changes > 0,
            "A start reserves its position at once, before the browser exists, and announces it.");
        h.Hosts.Release(h.Ids[0]);
        Check((await starting).Succeeded && w.ProfileAt(2) == h.Ids[0] && !w.IsReserved(h.Ids[0]) && h.Orchestrator.Slots[1] == h.Ids[0],
            "After the start the position holds the running session.");

        Check((await w.StartAsync(h.Ids[1])).Succeeded && w.PositionOf(h.Ids[1]) == 1, "Without a position a start takes the first empty one.");
        Check((await w.StartAsync(h.Ids[2], background: true)).Succeeded && w.PositionOf(h.Ids[2]) is null &&
              h.Sessions.Find(h.Ids[2])!.Presence == SessionPresence.Background,
            "A background start runs without a position.");
        SessionOperationResult shown = w.Show(h.Ids[2], 2);
        Check(shown.Succeeded && shown.DisplacedProfileId == h.Ids[0] && w.ProfileAt(2) == h.Ids[2] &&
              h.Sessions.GetStatus(h.Ids[0]) == ProfileSessionStatus.Running && w.PositionOf(h.Ids[0]) is null,
            "Showing a session in an occupied position moves the other one to the background; nothing stops.");
        int active = h.Sessions.ActiveCount;
        Check(w.ClearPosition(2).Succeeded && w.ProfileAt(2) is null && h.Sessions.ActiveCount == active &&
              h.Sessions.GetStatus(h.Ids[2]) == ProfileSessionStatus.Running,
            "Removing a session from a position never terminates it; it keeps running in the background.");
        Check(w.MoveToBackground(h.Ids[1]).Succeeded && w.FirstEmptyPosition(4) == 1 && h.Sessions.ActiveCount == active,
            "Moving to the background frees the position and keeps the session.");
        Check(w.Show(h.Ids[0], 4).Succeeded && w.Show(h.Ids[0], 4).Succeeded && h.Orchestrator.Slots.Assignments.Count(id => id == h.Ids[0]) == 1,
            "Showing twice never duplicates a session in the layout.");
        Check(h.Hosts.Created.Count == 3, "Layout changes created no browser: three starts, three hosts.");
        Check(w.Show(h.Ids[5], 1).Outcome == SessionOperationOutcome.NotActive && w.ProfileAt(1) is null && h.Hosts.Created.Count == 3,
            "A saved profile that is not running cannot be shown: no session starts from a layout change.");
        DynamicSessionTests.AssertThrows<ArgumentOutOfRangeException>(() => w.Show(h.Ids[0], 5));
        DynamicSessionTests.AssertThrows<ArgumentOutOfRangeException>(() => w.ProfileAt(0));
        Check(true, "Positions outside 1-4 are refused.");
        Check((await w.StopAsync(h.Ids[0])).Succeeded && w.PositionOf(h.Ids[0]) is null, "Stopping a session clears its position.");
        h.CheckInvariants();
        await h.ShutdownAndVerifyAsync(quiet: true);
        Check(true, "Workspace sessions shut down cleanly.");
    }

    static async Task TestWorkspaceFailureAndRetryAsync(string root)
    {
        Harness h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 3);
        SessionWorkspace<FakeEnvironment> w = Workspace(h);
        h.Hosts.FailNext(h.Ids[0]);
        SessionOperationResult failed = await w.StartAsync(h.Ids[0], 3);
        Check(failed.Outcome == SessionOperationOutcome.Failed && h.Sessions.GetStatus(h.Ids[0]) == ProfileSessionStatus.Failed &&
              h.Sessions.ActiveCount == 0 && h.Pool.EnvironmentCount == 0,
            "A failed start releases its capacity and environment.");
        Check(w.ProfileAt(3) == h.Ids[0] && w.IsReserved(h.Ids[0]) && h.Hosts.Last(h.Ids[0]) is { CleanedUp: true, Closed: true },
            "A failed start keeps its position, so its panel shows the error and Retry where it was.");
        Check((await w.RetryAsync(h.Ids[0])).Succeeded && w.ProfileAt(3) == h.Ids[0] && h.Orchestrator.Slots[2] == h.Ids[0],
            "Retry starts it again in the same position.");
        Check((await w.RetryAsync(h.Ids[0])).Outcome == SessionOperationOutcome.NotApplicable && h.Hosts.Created.Count == 2,
            "Retry of a running session does nothing.");

        h.Factory.FailNext = true;
        Check((await w.StartAsync(h.Ids[1], 1)).Outcome == SessionOperationOutcome.Failed && w.ProfileAt(1) == h.Ids[1],
            "An environment failure is handled like any failed start.");
        Check((await w.StartAsync(h.Ids[2], 1)).Succeeded && w.ProfileAt(1) == h.Ids[2] && !w.IsReserved(h.Ids[1]),
            "Another account may take a failed account's position; the failed one just loses its placeholder.");
        w.ForgetPosition(h.Ids[1]);
        Check(w.PositionOf(h.Ids[1]) is null && h.Sessions.GetStatus(h.Ids[1]) == ProfileSessionStatus.Failed,
            "Forgetting a failed account's position changes nothing else.");
        h.CheckInvariants();
        await h.ShutdownAndVerifyAsync(quiet: true);
    }

    static async Task TestWorkspaceEntitlementCannotBeBypassedAsync(string root)
    {
        ProfileRegistry registry = ProfileRegistry.CreateLegacy(slot => Path.Combine(root, $"Account{slot}"));
        var library = new GameLibrary(LegacyLibraryMapping.CreateInitial(null));
        LibraryGame game = library.AddGame("Alpha", "https://alpha.example/");
        string[] extra = Enumerable.Range(1, 3).Select(index => library.AddProfile(game.Id, $"Alpha {index}").Id).ToArray();
        foreach (string id in extra)
            registry.Add(LegacyLibraryMapping.ToSavedProfile(library.FindProfile(id)!, Path.Combine(root, "Profiles"), slot => Path.Combine(root, $"Account{slot}")));
        var sessions = new SessionManager(registry, SessionCapacity.FromEntitlement(1), new ThreadBoundUi());
        var hosts = new FakeHostFactory();
        var orchestrator = new SessionOrchestrator<FakeEnvironment>(sessions, new BrowserEnvironmentPool<FakeEnvironment>(new FakeEnvironmentFactory()),
            new LayoutSlots(), hosts, new FakeExitObserver());
        var w = new SessionWorkspace<FakeEnvironment>(orchestrator);

        Check((await w.StartAsync(SavedProfile.LegacyId(2), 2)).Decision == SessionStartDecision.ProfileNotEntitled && w.ProfileAt(2) is null,
            "FREE: Account 2 is refused through the workspace, and no position is reserved for it.");
        Check((await w.StartAsync(extra[0], 1)).Succeeded, "FREE: one saved library account may run.");
        Check((await w.StartAsync(SavedProfile.LegacyId(1), 2)).Decision == SessionStartDecision.LimitReached && w.ProfileAt(2) is null,
            "FREE: a second session is refused even into an empty position (sidebar Start).");
        Check((await w.StartAsync(extra[1], background: true)).Decision == SessionStartDecision.LimitReached,
            "FREE: a background start cannot bypass the limit.");
        Check((await w.RetryAsync(extra[1])).Outcome == SessionOperationOutcome.NotApplicable,
            "Retry (panel button) cannot start a profile that never failed.");
        Check(w.Show(extra[1], 1).Outcome == SessionOperationOutcome.NotActive,
            "Show in position (sidebar menu, top-bar buttons) cannot start a session.");
        Check(w.MoveToBackground(extra[0]).Succeeded && (await w.StartAsync(extra[1], 1)).Decision == SessionStartDecision.LimitReached,
            "A background session still counts: hiding the open account does not free its place.");
        Check(hosts.Created.Count == 1 && sessions.ActiveCount == 1, "Every refused path created no browser host.");

        sessions.UpdateMaxSessions(4);
        Check((await w.StartAsync(SavedProfile.LegacyId(2), 2)).Succeeded && (await w.StartAsync(extra[1], 3)).Succeeded &&
              (await w.StartAsync(extra[2], 4)).Succeeded,
            "PRO: four sessions in any mix of games and 1.x accounts.");
        Check((await w.StartAsync(SavedProfile.LegacyId(1), 1)).Decision == SessionStartDecision.LimitReached && sessions.ActiveCount == 4,
            "PRO: a fifth session is refused.");
        Task<SessionOperationResult>[] burst = Enumerable.Range(0, 6).Select(_ => w.StartAsync(SavedProfile.LegacyId(3), 1)).ToArray();
        await Task.WhenAll(burst);
        Check(burst.All(task => !task.Result.Succeeded) && sessions.ActiveCount == 4, "A burst of starts at the limit starts nothing.");

        sessions.UpdateMaxSessions(1);
        Check(sessions.ActiveCount == 4 && (await w.StartAsync(SavedProfile.LegacyId(1), 1)).Decision == SessionStartDecision.LimitReached,
            "A downgrade stops nothing (no enforcement policy yet) and refuses new starts until below the limit.");
        await orchestrator.ShutdownAsync();
        Check(sessions.ActiveCount == 0, "Shutdown stops every session.");
    }

    static async Task TestWorkspaceRapidStartStopAsync(string root)
    {
        Harness h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 2);
        SessionWorkspace<FakeEnvironment> w = Workspace(h);
        h.Hosts.Gate(h.Ids[0]);
        Task<SessionOperationResult> start = w.StartAsync(h.Ids[0], 1);
        Task<SessionOperationResult> stop = w.StopAsync(h.Ids[0]);
        h.Hosts.Release(h.Ids[0]);
        Check((await start).Outcome == SessionOperationOutcome.Cancelled && (await stop).Outcome == SessionOperationOutcome.Cancelled &&
              w.ProfileAt(1) is null && h.Sessions.ActiveCount == 0 && h.Pool.EnvironmentCount == 0,
            "Stop during start cancels it and releases position, capacity and environment.");
        for (int round = 0; round < 25; round++)
        {
            Task<SessionOperationResult> a = w.StartAsync(h.Ids[1], 2);
            Task<SessionOperationResult> b = w.StartAsync(h.Ids[1], 3);
            await Task.WhenAll(a, b);
            await w.StopAsync(h.Ids[1]);
        }
        Check(h.Sessions.ActiveCount == 0 && w.ProfileAt(2) is null && w.ProfileAt(3) is null && h.Pool.EnvironmentCount == 0,
            "25 rounds of rapid double-start and stop leave no session, position or environment behind.");
        Check(h.Hosts.Created.Count == 26, "Each round created exactly one browser host (the duplicate start was refused).");
        await h.ShutdownAndVerifyAsync(quiet: true);
    }

    static async Task TestRepairStyleReplacementAsync(string root)
    {
        Harness h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 3);
        SessionWorkspace<FakeEnvironment> w = Workspace(h);
        for (int index = 0; index < 3; index++) await w.StartAsync(h.Ids[index], index + 1);
        string marker = h.WriteMarker(h.Ids[1]);
        FakeHost oldHost = h.Hosts.Last(h.Ids[1]);
        FakeEnvironment oldEnvironment = h.Orchestrator.LeaseOf(h.Ids[1])!.Environment;
        FakeHost[] others = [h.Hosts.Last(h.Ids[0]), h.Hosts.Last(h.Ids[2])];
        h.Exits.Hold = true;
        Task<SessionOperationResult> stopping = w.StopAsync(h.Ids[1], keepPosition: true);
        Check(oldHost.Closed && h.Sessions.GetStatus(h.Ids[1]) == ProfileSessionStatus.Stopping && !stopping.IsCompleted,
            "Repair stops the session first: the browser closes, then DRIFTR waits for its process to exit.");
        h.Exits.ExitAll();
        await stopping;
        h.Exits.Hold = false;
        Check(w.ProfileAt(2) == h.Ids[1] && h.Sessions.GetStatus(h.Ids[1]) == ProfileSessionStatus.NotRunning && h.Sessions.ActiveCount == 2,
            "The stopped session's position stays reserved for the restart; its capacity is released meanwhile.");
        Check((await w.StartAsync(h.Ids[1], 2)).Succeeded && !ReferenceEquals(h.Hosts.Last(h.Ids[1]), oldHost) &&
              !ReferenceEquals(h.Orchestrator.LeaseOf(h.Ids[1])!.Environment, oldEnvironment) && h.Orchestrator.Slots[1] == h.Ids[1],
            "The restart uses a new browser and a new environment in the same position.");
        Check(File.Exists(marker) && h.Orchestrator.LeaseOf(h.Ids[1])!.Environment.Folder == h.Registry.Get(h.Ids[1]).Storage.UserDataFolder,
            "The same profile folder is reused and its data is kept.");
        Check(others.All(host => !host.Closed) && h.Hosts.Last(h.Ids[0]) == others[0] && h.Hosts.Last(h.Ids[2]) == others[1],
            "Other sessions are not touched by a repair.");
        Check((await w.StartAsync(h.Ids[2], 2)).Decision == SessionStartDecision.AlreadyActive, "A running account cannot be duplicated into another position.");
        await h.ShutdownAndVerifyAsync(quiet: true);
    }

    static async Task TestFaultedStopDoesNotWaitAsync(string root)
    {
        Harness h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 1, exitTimeout: TimeSpan.FromSeconds(30));
        SessionWorkspace<FakeEnvironment> w = Workspace(h);
        await w.StartAsync(h.Ids[0], 1);
        h.Hosts.Last(h.Ids[0]).Raise(BrowserHostEvent.BrowserProcessExited);
        Check(h.Sessions.GetStatus(h.Ids[0]) == ProfileSessionStatus.Faulted && w.ProfileAt(1) == h.Ids[0],
            "A crashed browser marks its session Faulted and keeps its position.");
        h.Exits.Hold = true;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await w.StopAsync(h.Ids[0]);
        Check(watch.Elapsed < TimeSpan.FromSeconds(5) && h.Exits.Requested == 0 && h.Sessions.ActiveCount == 0,
            "Stopping a crashed session does not wait for a browser process that already exited.");
        h.Exits.Hold = false;
        await w.StartAsync(h.Ids[0], 1);
        h.Hosts.Last(h.Ids[0]).Raise(BrowserHostEvent.BrowserProcessExited);
        Check((await w.RetryAsync(h.Ids[0])).Succeeded && w.ProfileAt(1) == h.Ids[0] && h.Sessions.GetStatus(h.Ids[0]) == ProfileSessionStatus.Running,
            "Restart of a crashed session (panel Restart) brings it back in the same position.");
        await h.ShutdownAndVerifyAsync(quiet: true);
    }

    static async Task TestSharedGroupStopAsync(string root)
    {
        Harness h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 0, sharedGroupProfiles: 2);
        SessionWorkspace<FakeEnvironment> w = Workspace(h);
        await w.StartAsync(h.Ids[0], 1);
        await w.StartAsync(h.Ids[1], 2);
        Check(h.Pool.EnvironmentCount == 1, "Experimental grouped profiles share one environment (not used by the app).");
        h.Exits.Hold = true;
        await w.StopAsync(h.Ids[0]);
        Check(h.Exits.Requested == 0 && h.Sessions.GetStatus(h.Ids[1]) == ProfileSessionStatus.Running,
            "Stopping one grouped session does not wait for the shared browser, which the other still uses.");
        h.Exits.Hold = false;
        await h.ShutdownAndVerifyAsync(quiet: true);
    }

    static async Task TestRemovingProfilesNeverAffectsRunningSessionsAsync(string root)
    {
        Harness h = Harness.Create(root, SessionCapacity.FromEntitlement(4), syntheticProfiles: 0);
        var library = new GameLibrary(LegacyLibraryMapping.CreateInitial(null));
        LibraryGame game = library.AddGame("Alpha", "https://alpha.example/");
        LibraryProfile running = library.AddProfile(game.Id, "Running");
        LibraryProfile failed = library.AddProfile(game.Id, "Failed");
        foreach (LibraryProfile profile in new[] { running, failed })
            h.Registry.Add(LegacyLibraryMapping.ToSavedProfile(profile, Path.Combine(root, "Profiles"), slot => Path.Combine(root, $"Account{slot}")));
        SessionWorkspace<FakeEnvironment> w = Workspace(h);
        await w.StartAsync(running.Id, 1);
        string marker = Path.Combine(h.Registry.Get(running.Id).Storage.UserDataFolder, "synthetic.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        File.WriteAllText(marker, "kept");
        h.Hosts.FailNext(failed.Id);
        await w.StartAsync(failed.Id, 2);

        DynamicSessionTests.AssertThrows<LibraryException>(() => library.RemoveProfile(running.Id, h.Sessions.IsActive));
        DynamicSessionTests.AssertThrows<LibraryException>(() => library.RemoveGame(game.Id, h.Sessions.IsActive));
        Check(h.Sessions.GetStatus(running.Id) == ProfileSessionStatus.Running && library.FindProfile(running.Id) is not null,
            "Removing a running account (or its game) is refused and the session keeps running.");
        library.RemoveProfile(failed.Id, h.Sessions.IsActive);
        w.ForgetPosition(failed.Id);
        Check(h.Registry.Remove(failed.Id) && w.ProfileAt(2) is null && h.Sessions.GetStatus(running.Id) == ProfileSessionStatus.Running,
            "A failed (inactive) account can be removed; its placeholder goes and nothing else changes.");
        await w.StopAsync(running.Id);
        library.RemoveGame(game.Id, h.Sessions.IsActive);
        Check(File.ReadAllText(marker) == "kept", "Removing accounts or games never deletes their browser data.");
        DynamicSessionTests.AssertThrows<InvalidOperationException>(() => ProfileRegistry.CreateLegacy(slot => Path.Combine(root, $"Account{slot}")).Remove(SavedProfile.LegacyId(1)));
        Check(true, "The session registry refuses to forget a DRIFTR 1.x account.");
        await h.ShutdownAndVerifyAsync(quiet: true);
    }

    // ---------------------------------------------------------------- sidebar

    static void TestSidebarStatesNeverClaimProgress()
    {
        var states = new (ProfileSessionStatus Status, SessionPresence? Presence, bool Entitled, SidebarSessionState Expected)[]
        {
            (ProfileSessionStatus.NotRunning, null, true, SidebarSessionState.Stopped),
            (ProfileSessionStatus.Sleeping, null, true, SidebarSessionState.Stopped),
            (ProfileSessionStatus.Starting, SessionPresence.Visible, true, SidebarSessionState.Starting),
            (ProfileSessionStatus.Running, SessionPresence.Visible, true, SidebarSessionState.Running),
            (ProfileSessionStatus.Running, SessionPresence.Background, true, SidebarSessionState.Background),
            (ProfileSessionStatus.Failed, null, true, SidebarSessionState.Failed),
            (ProfileSessionStatus.Faulted, SessionPresence.Visible, true, SidebarSessionState.Failed),
            (ProfileSessionStatus.Stopping, SessionPresence.Background, true, SidebarSessionState.Stopping),
            (ProfileSessionStatus.NotRunning, null, false, SidebarSessionState.Locked)
        };
        foreach (var (status, presence, entitled, expected) in states)
            Check(SidebarStates.Map(status, presence, entitled) == expected, $"Sidebar state: {status}/{presence?.ToString() ?? "-"} -> {expected}.");
        string[] texts = Enum.GetValues<SidebarSessionState>()
            .SelectMany(state => new[] { SidebarStates.Label(state, ProfileSessionStatus.Running), SidebarStates.Explanation(state) })
            .ToArray();
        Check(texts.Select(text => text.Replace("cannot tell whether the game is progressing", string.Empty, StringComparison.Ordinal))
                .All(text => !text.Contains("Online", StringComparison.OrdinalIgnoreCase) &&
                             !text.Contains("farming", StringComparison.OrdinalIgnoreCase) &&
                             !text.Contains("progress", StringComparison.OrdinalIgnoreCase) &&
                             !text.Contains("connected", StringComparison.OrdinalIgnoreCase)),
            "No state says \"Online\", \"connected\" or that the game is progressing.");
        Check(SidebarStates.Explanation(SidebarSessionState.Running).Contains("cannot tell whether the game is progressing") &&
              SidebarStates.Explanation(SidebarSessionState.Background).Contains("cannot tell whether the game is progressing"),
            "Open states say explicitly that DRIFTR cannot tell whether a game is progressing.");
        Check(SidebarStates.HoldsCapacity(ProfileSessionStatus.Stopping) && SidebarStates.HoldsCapacity(ProfileSessionStatus.Faulted) &&
              !SidebarStates.HoldsCapacity(ProfileSessionStatus.Failed) && !SidebarStates.HoldsCapacity(ProfileSessionStatus.Sleeping),
            "The sidebar counts exactly what the session manager counts toward the limit.");
    }

    static SidebarSessionView View(SessionManager sessions, SessionWorkspace<FakeEnvironment> workspace, string? selected = null) => new(
        sessions.GetStatus, id => sessions.Find(id)?.Presence,
        id => workspace.PositionOf(id) is int position ? $"position {position}" : "not in the layout",
        sessions.CanStart,
        id => sessions.Profiles.Find(id)?.LegacySlot is not int slot || sessions.Capacity.AllowsLegacySlot(slot),
        sessions.ActiveCount, sessions.MaxSessions, selected, sessions.Counts());

    static async Task TestSidebarModelAsync(string root)
    {
        ProfileRegistry registry = ProfileRegistry.CreateLegacy(slot => Path.Combine(root, $"Account{slot}"));
        var library = new GameLibrary(LegacyLibraryMapping.CreateInitial(null));
        var model = new SidebarModel();
        var sessions = new SessionManager(registry, SessionCapacity.FromEntitlement(1), new ThreadBoundUi());
        var hosts = new FakeHostFactory();
        var orchestrator = new SessionOrchestrator<FakeEnvironment>(sessions, new BrowserEnvironmentPool<FakeEnvironment>(new FakeEnvironmentFactory()),
            new LayoutSlots(), hosts, new FakeExitObserver());
        var w = new SessionWorkspace<FakeEnvironment>(orchestrator);

        model.Refresh(library, View(sessions, w));
        Check(model.HasGames && model.Rows.Count == 5 && model.UsageText == "0 of 1 sessions in use",
            "A DRIFTR 1.x library: the built-in game with the 1.x accounts; no first-game invitation.");
        Check(model.Rows.OfType<SidebarAccountRow>().Count(row => row.State == SidebarSessionState.Locked) == 3 &&
              model.Rows.OfType<SidebarAccountRow>().Single(row => row.ProfileId == SavedProfile.LegacyId(1)).CanStart,
            "FREE: Accounts 2-4 show as included with PRO; Account 1 can start.");

        LibraryGame alpha = library.AddGame("Alpha", "https://alpha.example/");
        LibraryGame beta = library.AddGame("Beta", "https://beta.example/");
        var added = new List<string>();
        for (int index = 0; index < 6; index++)
        {
            LibraryProfile profile = library.AddProfile(index % 2 == 0 ? alpha.Id : beta.Id, $"Account {index + 10}");
            registry.Add(LegacyLibraryMapping.ToSavedProfile(profile, Path.Combine(root, "Profiles"), slot => Path.Combine(root, $"Account{slot}")));
            added.Add(profile.Id);
        }
        sessions.UpdateMaxSessions(4);
        await w.StartAsync(added[0], 1);
        await w.StartAsync(added[1], 2);
        await w.StartAsync(added[2], background: true);
        hosts.FailNext(added[3]);
        await w.StartAsync(added[3], 3);
        await w.StartAsync(SavedProfile.LegacyId(1), 4);
        model.Refresh(library, View(sessions, w, selected: added[1]));
        SidebarAccountRow Row(string id) => model.Rows.OfType<SidebarAccountRow>().Single(row => row.ProfileId == id);
        Check(model.HasGames && model.Rows.Count == 3 + 4 + 6 && model.UsageText == "4 of 4 sessions in use" && model.LimitReached,
            "Many accounts across games are listed; 4 of 4 in use shows the limit as reached.");
        Check(model.CapacityDetail == "4 browsers running · 1 could not start (no slot used)" && model.RunningBrowsers == 4,
            "The capacity line separates running browsers from the failed start, which holds no slot.");
        Check(Row(added[0]).State == SidebarSessionState.Running && Row(added[2]).State == SidebarSessionState.Background &&
              Row(added[3]).State == SidebarSessionState.Failed && Row(added[4]).State == SidebarSessionState.Stopped,
            "Rows show Running, Background, Failed and Saved states from the session manager.");
        Check(!Row(added[3]).CanRetry && Row(added[3]).StartBlockedReason.Contains("All 4 sessions are open") && !Row(added[4]).CanStart &&
              Row(added[4]).StartBlockedReason.Contains("All 4 sessions are open"),
            "At the limit no Start or Retry is offered, and the reason is shown.");
        Check(Row(added[1]).IsSelected && Row(added[1]).Placement == "position 2" && Row(added[2]).Placement == "not in the layout",
            "The selected account and each open account's placement are shown.");

        SidebarRow[] before = model.Rows.ToArray();
        int created = hosts.Created.Count;
        int active = sessions.ActiveCount;
        model.SetExpanded(alpha.Id, false);
        model.Refresh(library, View(sessions, w));
        Check(model.Rows.Count == before.Length - 3 && sessions.ActiveCount == active && hosts.Created.Count == created &&
              sessions.GetStatus(added[0]) == ProfileSessionStatus.Running,
            "Collapsing a game hides its rows only: no session stops and no browser is created or closed.");
        model.SetExpanded(alpha.Id, true);
        model.Refresh(library, View(sessions, w));
        Check(model.Rows.Count == before.Length && model.Rows.All(row => before.Contains(row)),
            "Expanding again reuses the same row objects (the virtualised list keeps scroll position and focus).");

        await w.StopAsync(added[0]);
        model.Refresh(library, View(sessions, w));
        Check(Row(added[4]).CanStart && Row(added[3]).CanRetry && model.UsageText == "3 of 4 sessions in use",
            "Below the limit Start and Retry are offered again.");

        var big = new GameLibrary(LegacyLibraryMapping.CreateInitial(null));
        for (int gameIndex = 0; gameIndex < 20; gameIndex++)
        {
            LibraryGame game = big.AddGame($"Game {gameIndex}", $"https://g{gameIndex}.example/");
            for (int index = 0; index < 25; index++) big.AddProfile(game.Id, $"Account {index}");
        }
        var bigModel = new SidebarModel();
        var nothing = new SidebarSessionView(_ => ProfileSessionStatus.NotRunning, _ => null, _ => string.Empty,
            _ => SessionStartDecision.Started, _ => true, 0, 4, null);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        bigModel.Refresh(big, nothing);
        bigModel.Refresh(big, nothing);
        Check(bigModel.Rows.Count == 1 + 4 + 20 + 500 && watch.Elapsed < TimeSpan.FromSeconds(1),
            $"504 saved accounts in 21 games refresh twice in {watch.Elapsed.TotalMilliseconds:0} ms; saved accounts create no browser.");
        await orchestrator.ShutdownAsync();
    }

    // ---------------------------------------------------------------- resources

    static ResourceSnapshot Snapshot(SampleStatus status, int processes = 10, int inaccessible = 0, double? cpu = 12.34,
        long commit = 3L << 30, long workingSet = 1536L << 20) =>
        new(DateTimeOffset.UnixEpoch, status, status == SampleStatus.Failed ? "InvalidOperationException" : null, processes, inaccessible,
            new Dictionary<MonitoredProcessKind, int>(), commit, workingSet, 100L << 20, cpu, [], null, MemoryPressure.Normal, null,
            TimeSpan.FromMilliseconds(4));

    static void TestCapacityDetailSeparatesSlotsFromBrowsers()
    {
        static SessionCounts Counts(int active, int running, int starting = 0, int faulted = 0, int stopping = 0, int failed = 0) =>
            new(10, 4, active, starting, running, faulted, stopping, running, 0, 0, failed, 0);
        Check(SidebarStates.CapacityDetail(Counts(0, 0)) == "No browsers open", "No sessions: no browsers open.");
        string crashed = SidebarStates.CapacityDetail(Counts(4, 3, faulted: 1));
        Check(crashed.StartsWith("3 browsers running") && crashed.Contains("1 stopped unexpectedly (slot held until repaired)"),
            "4 slots in use with one crashed browser reads '3 browsers running · 1 stopped unexpectedly', not '4 open'.");
        string failed = SidebarStates.CapacityDetail(Counts(3, 3, failed: 1));
        Check(failed.Contains("3 browsers running") && failed.Contains("1 could not start (no slot used)"),
            "A failed start is listed and explicitly uses no slot.");
        Check(SidebarStates.CapacityDetail(Counts(2, 1, starting: 1)) == "1 browser running · 1 starting", "Starting browsers are not called running.");

        var summary = new ResourceSummary();
        DateTimeOffset at = DateTimeOffset.UnixEpoch;
        summary.Apply(Snapshot(SampleStatus.Complete) with { At = at }, 8);
        Check(!summary.CheckFreshness(at.AddSeconds(10), TimeSpan.FromSeconds(16)) && !summary.IsStale,
            "Figures within three sampling intervals are current.");
        Check(summary.CheckFreshness(at.AddSeconds(40), TimeSpan.FromSeconds(16)) && summary.IsStale &&
              summary.Availability.StartsWith("Out of date: last measured 40 s ago"),
            "Figures that stopped updating are labelled out of date instead of being shown as current.");
        summary.Apply(Snapshot(SampleStatus.Complete) with { At = at.AddSeconds(45) }, 8);
        Check(!summary.IsStale, "A new sample clears the out-of-date label.");
    }

    static void TestResourceSummaryFormatting()
    {
        var pending = ResourceSummary.Format(null, 8);
        Check(!pending.Available && pending.Ram == "—" && pending.Commit == "—" && pending.Availability.Contains("Measuring"),
            "Before the first sample the summary shows no numbers instead of inventing them.");
        var summary = new ResourceSummary();
        summary.MarkUnavailable();
        Check(!summary.IsAvailable && summary.Ram == "Unavailable" && summary.Availability.Contains("unavailable", StringComparison.OrdinalIgnoreCase),
            "When measurement cannot run at all, the summary says it is unavailable.");
        var failed = ResourceSummary.Format(Snapshot(SampleStatus.Failed, processes: 0, cpu: null, commit: 0, workingSet: 0), 8);
        Check(!failed.Available && failed.Ram == "Unavailable" && failed.Availability.Contains("unavailable", StringComparison.OrdinalIgnoreCase), "A failed sample is shown as unavailable.");
        var complete = ResourceSummary.Format(Snapshot(SampleStatus.Complete), 8);
        Check(complete.Available && complete.Ram == "1.50 GB" && complete.Commit == "3.00 GB" && complete.Cpu.Contains("12.3 %") &&
              complete.Cpu.Contains("8 logical processors"),
            "Totals show private working set and private commit separately, and CPU normalised to all logical processors.");
        var partial = ResourceSummary.Format(Snapshot(SampleStatus.Partial, processes: 10, inaccessible: 2), 8);
        Check(partial.Available && partial.Availability.Contains("2 of 10"), "A partial sample says how many processes could not be read.");
        var first = ResourceSummary.Format(Snapshot(SampleStatus.Complete, cpu: null), 8);
        Check(first.Cpu.Contains("Measuring"), "CPU needs two samples; the first says it is measuring.");
        Check(ResourceSummary.Bytes(512L << 20) == "512 MB", "Sizes below 1 GB are shown in MB.");
    }

    static async Task TestResourceMonitorSamplesOffTheUiThreadAsync()
    {
        int uiThread = Environment.CurrentManagedThreadId;
        var source = new ThreadRecordingSource();
        var reader = new SlowReader();
        var sampler = new ResourceSampler(source, reader, clock: () => DateTimeOffset.UnixEpoch, logicalProcessors: 4);
        using var monitor = new ResourceMonitor(sampler, System.Windows.Threading.Dispatcher.CurrentDispatcher, TimeSpan.FromSeconds(5));
        Task<ResourceSnapshot?> first = monitor.SampleAsync();
        Task<ResourceSnapshot?> overlapping = monitor.SampleAsync();
        Check(overlapping.IsCompleted && overlapping.Result is null && monitor.SkippedTicks == 1,
            "A tick that arrives while a sample is running is skipped, not queued.");
        reader.Release.SetResult();
        ResourceSnapshot? snapshot = await first;
        Check(snapshot is { Processes: 2 } && source.Threads.All(thread => thread == uiThread) && reader.Threads.All(thread => thread != uiThread),
            "Process discovery runs on the UI thread and counter reads on a worker thread.");
        Check(monitor.Latest == snapshot && Environment.CurrentManagedThreadId == uiThread, "The result is published back on the UI thread.");
        monitor.Dispose();
        Check(await monitor.SampleAsync() is null, "A disposed monitor samples nothing.");
    }

    sealed class ThreadRecordingSource : IMonitoredProcessSource
    {
        public List<int> Threads { get; } = [];
        public IReadOnlyList<MonitoredProcess> Discover()
        {
            Threads.Add(Environment.CurrentManagedThreadId);
            return [new MonitoredProcess(101, MonitoredProcessKind.Host, null), new MonitoredProcess(102, MonitoredProcessKind.Browser, "env")];
        }
    }

    sealed class SlowReader : IProcessCounterReader
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Collections.Concurrent.ConcurrentBag<int> Threads { get; } = [];
        public ProcessCounters? TryRead(int processId)
        {
            Threads.Add(Environment.CurrentManagedThreadId);
            Release.Task.Wait(TimeSpan.FromSeconds(10));
            return new ProcessCounters(10L << 20, 5L << 20, processId, TimeSpan.FromSeconds(1));
        }
    }

    // ---------------------------------------------------------------- helpers

    static string Printable(string text)
    {
        var builder = new StringBuilder();
        foreach (char c in text.Length > 60 ? text[..60] + "…" : text)
            builder.Append(char.IsControl(c) || c is '\u202E' or '\u200F' ? $"\\u{(int)c:X4}" : c.ToString());
        return builder.ToString();
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS: {message}");
    }
}
