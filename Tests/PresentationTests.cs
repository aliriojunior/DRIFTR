using System.Text;
using System.Text.RegularExpressions;
using PokeQuad.Library;
using PokeQuad.Presentation;
using PokeQuad.Resources;
using PokeQuad.Sessions;

/// <summary>
/// DRIFTR 2.0 Phase 4A presentation layer: interface texts (English and Portuguese), the separate UI preferences
/// file, sidebar sizing and modes, capacity segments and labels, game monograms, the command catalogue that proves
/// every 1.x capability still has a place, state texts and the resource summary's presentation. Pure logic with
/// synthetic data under the test root; no window, WebView2, real profile or network.
/// </summary>
static class PresentationTests
{
    public static void Run(string root)
    {
        UiLanguage original = UiText.Instance.Language;
        try
        {
            TestTextsAreCompleteAndHonest();
            TestLanguageSwitchNotifiesOnce();
            TestUiSettingsRoundTripAndNormalization(Path.Combine(root, "roundtrip"));
            TestUiSettingsCorruptionAndNewerSchema(Path.Combine(root, "damaged"));
            TestSidebarLayout();
            TestCapacityPresentation();
            TestGameIdentity();
            TestCommandCatalogCoversEveryCapability();
            TestStatePresentation();
            TestResourceSummaryPresentation();
            TestHardeningRefinements(Path.Combine(root, "hardening"));
            TestSidebarModelPresentation();
        }
        finally
        {
            UiText.Instance.Language = original;
        }
    }

    // ------------------------------------------------------------------ texts

    static void TestTextsAreCompleteAndHonest()
    {
        var placeholder = new Regex(@"\{(\d+)[^}]*\}");
        foreach (string key in UiText.Keys)
        {
            string en = UiText.Get(key, UiLanguage.English), pt = UiText.Get(key, UiLanguage.Portuguese);
            Check(en.Length > 0 && pt.Length > 0, $"Text {key} exists in both languages.");
            string[] enArgs = placeholder.Matches(en).Select(match => match.Groups[1].Value).Distinct().Order().ToArray();
            string[] ptArgs = placeholder.Matches(pt).Select(match => match.Groups[1].Value).Distinct().Order().ToArray();
            Check(enArgs.SequenceEqual(ptArgs), $"Text {key} uses the same placeholders in English and Portuguese.");
        }
        int translated = UiText.Keys.Count(key => UiText.Get(key, UiLanguage.English) != UiText.Get(key, UiLanguage.Portuguese));
        Check(translated > UiText.Keys.Count * 0.8, $"{translated} of {UiText.Keys.Count} texts are translated (names such as DRIFTR and PRO stay the same).");

        string[] forbidden = ["online", "connected", "playing", "progress", "conectad", "jogando", "progredindo", "farming"];
        foreach (string key in UiText.Keys.Where(key => key.StartsWith("state.", StringComparison.Ordinal) ||
                                                        key.StartsWith("panel.status.", StringComparison.Ordinal) && key != "panel.status.tooltip" ||
                                                        key.StartsWith("capacity.", StringComparison.Ordinal)))
            foreach (UiLanguage language in new[] { UiLanguage.English, UiLanguage.Portuguese })
            {
                string text = UiText.Get(key, language).ToLowerInvariant();
                Check(!forbidden.Any(text.Contains), $"Status text {key} ({language}) never claims a game is online, connected or progressing.");
            }
        Check(UiText.Get("state.Stopped", UiLanguage.English) == "Saved" && UiText.Get("state.Running", UiLanguage.English) == "Running" &&
              UiText.Get("state.Background", UiLanguage.English) == "Background" && UiText.Get("state.Failed", UiLanguage.English) == "Failed" &&
              UiText.Get("state.Starting", UiLanguage.English) == "Starting" && UiText.Get("state.Stopping", UiLanguage.English) == "Stopping",
            "The six session labels are Saved, Starting, Running, Background, Failed and Stopping.");
        Check(UiText.Get("brand.tagline", UiLanguage.English) == "The browser built for Idle Games" &&
              UiText.Get("brand.promise", UiLanguage.English) == "Multiple games. Multiple accounts. One browser.",
            "The product identity texts are the 2.0 tagline and promise (the old slogan is gone).");
        Check(UiText.Get("no.such.key", UiLanguage.Portuguese) == "no.such.key", "A missing key shows the key instead of failing.");
    }

    static void TestLanguageSwitchNotifiesOnce()
    {
        UiText text = UiText.Instance;
        text.Language = UiLanguage.English;
        int itemChanges = 0, languageChanges = 0;
        void OnProperty(object? _, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == "Item[]") itemChanges++; }
        void OnLanguage(object? _, EventArgs e) => languageChanges++;
        text.PropertyChanged += OnProperty;
        text.LanguageChanged += OnLanguage;
        text.Language = UiLanguage.Portuguese;
        text.Language = UiLanguage.Portuguese;
        string portuguese = text["sidebar.library"];
        string formatted = text.Format("res.stale.detail", 12);
        text.Language = UiLanguage.English;
        text.PropertyChanged -= OnProperty;
        text.LanguageChanged -= OnLanguage;
        Check(itemChanges == 2 && languageChanges == 2, "Switching language notifies bound texts once per real change (repeats are ignored).");
        Check(portuguese != text["sidebar.library"] && formatted.Contains("12", StringComparison.Ordinal),
            "Indexed and formatted texts follow the current language.");
    }

    // ------------------------------------------------------------------ UI preferences

    static void TestUiSettingsRoundTripAndNormalization(string root)
    {
        var store = new UiSettingsStore(root);
        Check(store.Load().SameAs(UiSettings.Default) && !File.Exists(store.FilePath), "No file: defaults, and loading writes nothing.");
        Check(UiSettingsStore.FileName == "ui-settings.json" && Path.GetFileName(store.FilePath) == "ui-settings.json",
            "Presentation preferences have their own file, separate from settings.json and library.json.");
        var custom = new UiSettings
        {
            SidebarWidth = 333, SidebarMode = SidebarMode.Rail, Language = UiLanguage.Portuguese, ResourceDetailsExpanded = false,
            CollapsedGameIds = ["game-alpha", "game-alpha", "../escape", "game-beta"]
        };
        Check(store.Save(custom), "UI preferences save.");
        UiSettings loaded = new UiSettingsStore(root).Load();
        Check(loaded.SidebarWidth == 333 && loaded.SidebarMode == SidebarMode.Rail && loaded.Language == UiLanguage.Portuguese &&
              !loaded.ResourceDetailsExpanded && loaded.CollapsedGameIds.SequenceEqual(["game-alpha", "game-beta"]),
            "UI preferences round-trip; duplicate and unsafe collapsed-game ids are dropped.");
        Check(Directory.GetFiles(root, "*.tmp").Length == 0, "Saving leaves no temporary file.");
        string json = File.ReadAllText(store.FilePath, Encoding.UTF8);
        Check(json.Contains("\"Rail\"", StringComparison.Ordinal) && json.Contains("\"Portuguese\"", StringComparison.Ordinal),
            "Enums are written as names, so the file is readable and stable.");

        Check(new UiSettings { SidebarWidth = 9999 }.Normalize().SidebarWidth == SidebarLayout.MaximumWidth &&
              new UiSettings { SidebarWidth = 10 }.Normalize().SidebarWidth == SidebarLayout.MinimumWidth &&
              new UiSettings { SidebarWidth = double.NaN }.Normalize().SidebarWidth == SidebarLayout.DefaultWidth &&
              new UiSettings { SidebarMode = (SidebarMode)42, Language = (UiLanguage)7 }.Normalize() is { SidebarMode: SidebarMode.Expanded, Language: UiLanguage.English },
            "Out-of-range widths clamp, a non-number width becomes the default and unknown modes or languages fall back.");
        File.WriteAllText(store.FilePath, "{\"SchemaVersion\":1,\"SidebarWidth\":\"NaN\",\"SidebarMode\":\"Hidden\"}");
        Check(new UiSettingsStore(root).Load() is { SidebarMode: SidebarMode.Hidden, SidebarWidth: SidebarLayout.DefaultWidth },
            "A hand-edited file with a non-number width loads with the default width.");
    }

    static void TestUiSettingsCorruptionAndNewerSchema(string root)
    {
        Directory.CreateDirectory(root);
        var store = new UiSettingsStore(root);
        foreach (string damaged in new[] { "", "{", "[]", "null", "{\"SidebarMode\":\"Sideways\"}", new string('{', 100) })
        {
            File.WriteAllText(store.FilePath, damaged);
            Check(new UiSettingsStore(root).Load().SameAs(UiSettings.Default) && File.ReadAllText(store.FilePath) == damaged,
                $"A damaged preferences file ({damaged.Length} chars) gives defaults and is left in place until the next save.");
        }
        Check(store.Save(UiSettings.Default with { Language = UiLanguage.Portuguese }) && new UiSettingsStore(root).Load().Language == UiLanguage.Portuguese,
            "The next save replaces a damaged file.");

        const string newer = "{\"SchemaVersion\":99,\"SidebarWidth\":300,\"FutureOption\":true}";
        File.WriteAllText(store.FilePath, newer);
        var newerStore = new UiSettingsStore(root);
        Check(newerStore.Load().SameAs(UiSettings.Default) && newerStore.IsReadOnly && !newerStore.Save(UiSettings.Default with { SidebarWidth = 400 }) &&
              File.ReadAllText(store.FilePath) == newer,
            "A file from a newer DRIFTR is used as defaults and never overwritten.");
    }

    // ------------------------------------------------------------------ sidebar

    static void TestSidebarLayout()
    {
        Check(SidebarLayout.ClampWidth(100) == 232 && SidebarLayout.ClampWidth(1000) == 440 && SidebarLayout.ClampWidth(301.4) == 301 &&
              SidebarLayout.ClampWidth(double.PositiveInfinity) == SidebarLayout.DefaultWidth,
            "Sidebar widths clamp to 232–440 px and round to whole pixels.");
        Check(SidebarLayout.MaximumFor(1920) == 440 && SidebarLayout.MaximumFor(800) == 360 && SidebarLayout.MaximumFor(400) == 232 &&
              SidebarLayout.MaximumFor(0) == SidebarLayout.MaximumWidth,
            "The widest sidebar always leaves the browsers at least 55 % of the window (never below the minimum).");
        Check(SidebarLayout.ColumnWidth(SidebarMode.Expanded, 420, 800) == 360 && SidebarLayout.ColumnWidth(SidebarMode.Expanded, 300, 1600) == 300 &&
              SidebarLayout.ColumnWidth(SidebarMode.Rail, 420, 800) == 60 && SidebarLayout.ColumnWidth(SidebarMode.Hidden, 420, 800) == 0,
            "Column widths: expanded (clamped to the window), rail 60 px, hidden 0.");
        Check(SidebarLayout.Toggle(SidebarMode.Expanded) == SidebarMode.Rail && SidebarLayout.Toggle(SidebarMode.Rail) == SidebarMode.Expanded &&
              SidebarLayout.Toggle(SidebarMode.Hidden) == SidebarMode.Expanded &&
              SidebarLayout.ToggleHidden(SidebarMode.Expanded) == SidebarMode.Hidden && SidebarLayout.ToggleHidden(SidebarMode.Rail) == SidebarMode.Hidden &&
              SidebarLayout.ToggleHidden(SidebarMode.Hidden) == SidebarMode.Expanded,
            "The sidebar button toggles expanded ⇄ icons; Ctrl+B hides and restores it.");
        Check(SidebarLayout.EffectiveMode(SidebarMode.Expanded, 853) == SidebarMode.Rail && SidebarLayout.EffectiveMode(SidebarMode.Expanded, 1024) == SidebarMode.Expanded &&
              SidebarLayout.EffectiveMode(SidebarMode.Hidden, 853) == SidebarMode.Hidden && SidebarLayout.EffectiveMode(SidebarMode.Expanded, double.NaN) == SidebarMode.Expanded,
            "Compact windows (below 960 px, e.g. 1280×720 at 150 %) show the icon rail without changing the saved preference.");
        Check(SidebarLayout.ToggleFor(SidebarMode.Expanded, 853) == SidebarMode.Hidden && SidebarLayout.ToggleFor(SidebarMode.Hidden, 853) == SidebarMode.Expanded &&
              SidebarLayout.ToggleFor(SidebarMode.Expanded, 1400) == SidebarMode.Rail,
            "In a compact window the sidebar button switches between icons and hidden; otherwise expanded ⇄ icons.");
    }

    // ------------------------------------------------------------------ capacity

    static SessionCounts Counts(int active, int running, int starting = 0, int faulted = 0, int stopping = 0, int failed = 0, int limit = 4) =>
        new(10, limit, active, starting, running, faulted, stopping, running, 0, 0, failed, Math.Max(0, active - limit));

    static void TestCapacityPresentation()
    {
        CapacitySegmentKind[] Kinds(SessionCounts? counts, int active, int limit) =>
            CapacityPresentation.Segments(counts, active, limit).Select(segment => segment.Kind).ToArray();
        Check(Kinds(Counts(4, 3, faulted: 1), 4, 4).SequenceEqual([CapacitySegmentKind.Running, CapacitySegmentKind.Running, CapacitySegmentKind.Running, CapacitySegmentKind.Faulted]),
            "4 of 4 with a crashed browser: three running segments and one held (faulted) segment.");
        Check(Kinds(Counts(2, 1, starting: 1, failed: 1), 2, 4).SequenceEqual([CapacitySegmentKind.Running, CapacitySegmentKind.Starting, CapacitySegmentKind.Free, CapacitySegmentKind.Free]),
            "A failed start uses no segment (its capacity was released); a starting browser does.");
        Check(Kinds(null, 2, 4).SequenceEqual([CapacitySegmentKind.Running, CapacitySegmentKind.Running, CapacitySegmentKind.Free, CapacitySegmentKind.Free]),
            "Without detailed counts the active number fills the segments.");
        IReadOnlyList<CapacitySegment> over = CapacityPresentation.Segments(Counts(5, 5, limit: 4), 5, 4);
        Check(over.Count == 5 && over.Take(4).All(segment => !segment.IsOverLimit) && over[4].IsOverLimit,
            "After a downgrade, sessions above the limit are marked over the limit (nothing is closed).");

        foreach (SessionCounts counts in new[] { Counts(0, 0), Counts(1, 1), Counts(4, 3, faulted: 1), Counts(3, 1, starting: 1, stopping: 1, failed: 2) })
            Check(CapacityPresentation.Describe(counts, UiLanguage.English) == SidebarStates.CapacityDetail(counts),
                $"English capacity text is identical to Phase 3: \"{SidebarStates.CapacityDetail(counts)}\".");
        Check(CapacityPresentation.Describe(Counts(4, 3, faulted: 1), UiLanguage.Portuguese) ==
              "3 navegadores em execução · 1 parou inesperadamente (vaga mantida até reparar)",
            "Portuguese capacity text explains the held slot.");
        Check(CapacityPresentation.Describe(null, UiLanguage.English) == string.Empty, "No counts, no detail line.");
    }

    static void TestGameIdentity()
    {
        Check(GameIdentity.Initials("Alpha Quest") == "AQ" && GameIdentity.Initials("gamma") == "G" && GameIdentity.Initials("idle-heroes_v2") == "IH" &&
              GameIdentity.Initials("  ") == "?" && GameIdentity.Initials(null) == "?" && GameIdentity.Initials("!!! 42 Towers") == "4T" &&
              GameIdentity.Initials("Évora Ímpar") == "ÉÍ" && GameIdentity.Initials("🐉 Dragon") == "D",
            "Game monograms are deterministic, keep accented letters and ignore symbols; no icon is downloaded.");
        string combining = GameIdentity.Initials("école");
        Check(combining == "É", "A letter with a combining accent stays one text element.");
    }

    // ------------------------------------------------------------------ commands

    static void TestCommandCatalogCoversEveryCapability()
    {
        IReadOnlyList<UiCommand> all = CommandCatalog.All;
        Check(all.Select(command => command.Id).Distinct().Count() == all.Count, "Command ids are unique.");
        Check(all.All(command => UiText.Has(command.LabelKey)), "Every command has a localized label.");
        string[] shortcuts = all.Where(command => command.Shortcut is not null).Select(command => command.Shortcut!).ToArray();
        Check(shortcuts.Distinct().Count() == shortcuts.Length, "No two commands share a keyboard shortcut.");
        // The DRIFTR 1.x top bar and panel toolbar, item by item.
        string[] legacy =
        [
            "position.1", "position.2", "position.3", "position.4", "layout.solo", "layout.duo", "layout.duoOrientation", "layout.three",
            "layout.quad", "view.toolbars", "view.restoreAll", "view.resetLayout", "app.upgrade", "app.updates", "account.signOut",
            "account.signOutAll", "account.device", "diag.restartSession", "panel.back", "panel.forward", "panel.reload", "panel.home",
            "panel.popout", "panel.maximize", "panel.zoomIn", "panel.zoomOut", "panel.zoomReset", "panel.rename", "panel.accent", "panel.repair"
        ];
        string[] missing = legacy.Where(id => all.All(command => command.Id != id)).ToArray();
        Check(missing.Length == 0, $"Every DRIFTR 1.x top-bar and panel capability has a place in the redesign{(missing.Length > 0 ? ": missing " + string.Join(", ", missing) : "")}.");
        Check(all.Single(command => command.Id == "diag.restartSession").DiagnosticsOnly && all.Count(command => command.DiagnosticsOnly) == 1,
            "Only Restart session is diagnostics-only.");
        Check(all.Where(command => command.Location == CommandLocation.AccountMenu).Select(command => command.Id).Order()
                 .SequenceEqual(["account.device", "account.signOut", "account.signOutAll", "app.updates", "view.resetLayout"]),
            "Secondary account actions live in the account menu.");
    }

    static void TestStatePresentation()
    {
        UiText.Instance.Language = UiLanguage.English;
        foreach (SidebarSessionState state in Enum.GetValues<SidebarSessionState>())
            Check(StatePresentation.Short(state).Length > 0 && StatePresentation.Explanation(state, false).Length > 0, $"State {state} has a label and an explanation.");
        Check(StatePresentation.Line(SidebarSessionState.Running, false, "Position 2") == "Running · Position 2" &&
              StatePresentation.Line(SidebarSessionState.Failed, true, string.Empty) == "Browser stopped unexpectedly" &&
              StatePresentation.Line(SidebarSessionState.Failed, false, string.Empty) == "Failed",
            "Row lines combine the state with the placement; a crash reads differently from a failed start.");
        Check(StatePresentation.Explanation(SidebarSessionState.Failed, true).Contains("keeps its session", StringComparison.Ordinal),
            "A crashed browser's explanation says it still holds its session.");
        Check(StatePresentation.Blocked(SessionStartDecision.LimitReached, 4).Contains('4') && StatePresentation.Blocked(SessionStartDecision.Started, 4) == string.Empty &&
              StatePresentation.Blocked(SessionStartDecision.ProfileNotEntitled, 1).Length > 0,
            "Blocked reasons name the limit; an allowed start has none.");
        UiText.Instance.Language = UiLanguage.Portuguese;
        Check(StatePresentation.Short(SidebarSessionState.Stopped) == "Salva" && StatePresentation.Short(SidebarSessionState.Background) == "Segundo plano",
            "State labels are translated.");
        UiText.Instance.Language = UiLanguage.English;
    }

    // ------------------------------------------------------------------ resources

    static ResourceSnapshot Snapshot(SampleStatus status = SampleStatus.Complete, double? cpu = 12.5, bool system = true, int inaccessible = 0) => new(
        DateTimeOffset.UtcNow, status, null, 8, inaccessible, new Dictionary<MonitoredProcessKind, int>(),
        PrivateCommitBytes: 2L << 30, PrivateWorkingSetBytes: 1L << 30, HostPrivateCommitBytes: 100L << 20, cpu, [],
        system ? new SystemMemoryInfo(16L << 30, 8L << 30, 10L << 30, 32L << 30, 50, false) : null, MemoryPressure.Normal, null, TimeSpan.FromMilliseconds(5));

    static void TestResourceSummaryPresentation()
    {
        UiText.Instance.Language = UiLanguage.English;
        var summary = new ResourceSummary();
        Check(summary.State == ResourceDisplayState.Measuring && !summary.HasRamBar && !summary.HasCpuBar, "Before the first sample: measuring, no bars.");

        summary.Apply(Snapshot(), 16);
        Check(summary.State == ResourceDisplayState.Live && summary.HasRamBar && Math.Abs(summary.RamFraction - 1.0 / 16) < 1e-9 &&
              summary.HasCommitBar && Math.Abs(summary.CommitFraction - 2.0 / 32) < 1e-9 && summary.HasCpuBar && Math.Abs(summary.CpuFraction - 0.125) < 1e-9,
            "Bars use real denominators only: working set of physical RAM, commit of the commit limit, CPU of the whole machine.");
        Check(summary.RamCaption == "of 16.00 GB RAM" && summary.RamDisplay == "1.00 GB" && summary.CpuCaption == "of all 16 logical processors" && summary.DetailText == "8 measured DRIFTR processes, each counted once",
            "Captions name the denominators and say each process is counted once.");

        summary.Apply(Snapshot(cpu: null, system: false), 16);
        Check(!summary.HasRamBar && !summary.HasCommitBar && !summary.HasCpuBar && summary.CpuValue == "—" && summary.CpuCaption == "Needs a second sample",
            "Without system totals no memory bar is drawn; the first CPU sample says it needs a second one.");

        summary.Apply(Snapshot(SampleStatus.Partial, inaccessible: 2), 16);
        Check(summary.State == ResourceDisplayState.Partial && summary.DetailText == "2 of 8 processes could not be read", "Partial samples say how many processes were unreadable.");

        summary.Apply(Snapshot(), 16);
        Check(summary.CheckFreshness(DateTimeOffset.UtcNow.AddSeconds(30), TimeSpan.FromSeconds(16)) && summary.State == ResourceDisplayState.Stale &&
              summary.StatusText == "Out of date" && summary.Ram.EndsWith("B", StringComparison.Ordinal),
            "Old figures stay visible but are labelled out of date.");

        UiText.Instance.Language = UiLanguage.Portuguese;
        summary.Apply(Snapshot(), 16);
        Check(summary.StatusText == "Ao vivo" && summary.RamCaption == "de 16,00 GB de RAM" && summary.RamDisplay == "1,00 GB" && summary.CpuValue == "12,5 %",
            "The summary follows the interface language, including the decimal separator.");
        summary.MarkUnavailable();
        Check(summary.State == ResourceDisplayState.Unavailable && !summary.HasRamBar && summary.StatusText == "Indisponível" && summary.RamDisplay == "Indisponível", "Unavailable measurement shows no numbers or bars.");
        UiText.Instance.Language = UiLanguage.English;
    }

    // ------------------------------------------------------------------ Phase 4A hardening refinements

    static void TestHardeningRefinements(string root)
    {
        // Density: optional field of schema 1; older files read as Comfortable; unknown values fall back.
        var store = new UiSettingsStore(root);
        Check(UiSettings.Default.SidebarDensity == SidebarDensity.Comfortable && UiSettings.CurrentSchemaVersion == 1,
            "Library density defaults to Comfortable and the UI preferences schema stays at version 1.");
        Check(store.Save(new UiSettings { SidebarDensity = SidebarDensity.Compact }) &&
              new UiSettingsStore(root).Load().SidebarDensity == SidebarDensity.Compact &&
              File.ReadAllText(store.FilePath, Encoding.UTF8).Contains("\"SidebarDensity\": \"Compact\"", StringComparison.Ordinal),
            "Compact density round-trips through ui-settings.json by name.");
        File.WriteAllText(store.FilePath, "{\"SchemaVersion\":1,\"SidebarMode\":\"Rail\"}");
        Check(new UiSettingsStore(root).Load() is { SidebarDensity: SidebarDensity.Comfortable, SidebarMode: SidebarMode.Rail },
            "A Phase 4A file without a density reads as Comfortable and keeps its other preferences.");
        Check(new UiSettings { SidebarDensity = (SidebarDensity)9 }.Normalize().SidebarDensity == SidebarDensity.Comfortable &&
              !new UiSettings { SidebarDensity = SidebarDensity.Compact }.SameAs(UiSettings.Default),
            "An unknown density falls back to Comfortable, and a density change counts as a change (it is saved).");
        File.WriteAllText(store.FilePath, "{\"SchemaVersion\":1,\"SidebarDensity\":\"Spacious\"}");
        Check(new UiSettingsStore(root).Load().SameAs(UiSettings.Default), "An unreadable density gives defaults without throwing.");

        // Future local game icons: only absolute local .png/.ico paths; never URLs, shares or relative paths.
        string icon = Path.Combine(root, "icons", "alpha.png");
        Check(GameIdentity.IsAllowedLocalIcon(icon) && GameIdentity.IsAllowedLocalIcon(@"C:\Games\Icons\beta.ICO"),
            "An absolute local .png or .ico path is an allowed game icon.");
        foreach (string refused in new[]
                 {
                     "https://alpha.example/favicon.ico", "http://127.0.0.1:5000/icon.png", "file:///C:/icons/a.png", @"\server\share\a.png",
                     "//server/share/a.png", @"\?\C:\icons\a.png", @"icons\a.png", @"C:icons\a.png", @"C:\icons\..\..\Windows\a.png",
                     @"C:\icons\a.svg", @"C:\icons\a.exe", @"C:\icons\a.png.lnk", "", "   ", null!
                 })
            Check(!GameIdentity.IsAllowedLocalIcon(refused), $"A game icon path is refused: '{refused ?? "(null)"}'.");

        // Resource card sessions line: counts from the session manager, never memory per session.
        UiText.Instance.Language = UiLanguage.English;
        Check(ResourceSummary.SessionsLine(null, UiText.Instance) == "No browser running" &&
              ResourceSummary.SessionsLine(Counts(0, 0, limit: 4), UiText.Instance) == "No browser running",
            "With no browser the sessions line says so.");
        SessionCounts four = new(6, 4, 4, 0, 4, 0, 0, 3, 1, 0, 0, 0);
        Check(ResourceSummary.SessionsLine(four, UiText.Instance) == "4 running · 3 visible · 1 background",
            "The sessions line separates running, visible and background browsers.");
        UiText.Instance.Language = UiLanguage.Portuguese;
        Check(ResourceSummary.SessionsLine(four, UiText.Instance) == "4 em execução · 3 visíveis · 1 em segundo plano",
            "The sessions line is translated.");
        var summary = new ResourceSummary();
        summary.SetSessions(four);
        UiText.Instance.Language = UiLanguage.English;
        summary.Relocalize();
        Check(summary.SessionsText == "4 running · 3 visible · 1 background", "The sessions line follows a language switch.");

        // Start hint: shown while nothing is open and the library has accounts; gone once a session is open.
        var library = new GameLibrary(LegacyLibraryMapping.CreateInitial(null));
        var model = new SidebarModel();
        SidebarSessionView View(int active) => new(_ => active > 0 ? ProfileSessionStatus.Running : ProfileSessionStatus.NotRunning,
            _ => null, _ => string.Empty, _ => SessionStartDecision.Started, _ => true, active, 4, null, Counts(active, active, limit: 4));
        model.Refresh(library, View(0));
        Check(model.ShowStartHint == library.Profiles.Count > 0, "With nothing open the sidebar explains how to start an account.");
        model.Refresh(library, View(1));
        Check(!model.ShowStartHint, "Once a session is open the start hint disappears.");
        Check(model.Rows.OfType<SidebarAccountRow>().All(row => row.AccessibleStatus == row.StatusLine) &&
              model.Rows.OfType<SidebarGameRow>().All(row => row.AccessibleStatus == row.LocalSummary),
            "Every row exposes its status to screen readers (also when compact rows hide the status line).");

        // Branding in About.
        Check(UiText.Instance["brand.statement"] == "DRIFTR — The browser built for Idle Games." &&
              UiText.Instance["brand.promise"] == "Multiple games. Multiple accounts. One browser.",
            "About states the brand line and the promise exactly once each.");
    }

    // ------------------------------------------------------------------ sidebar model

    static void TestSidebarModelPresentation()
    {
        UiText.Instance.Language = UiLanguage.English;
        var library = new GameLibrary(LegacyLibraryMapping.CreateInitial(null));
        LibraryGame alpha = library.AddGame("Alpha Quest", "https://alpha.example/");
        string[] ids = Enumerable.Range(1, 3).Select(index => library.AddProfile(alpha.Id, $"Alpha {index}").Id).ToArray();
        var statuses = new Dictionary<string, ProfileSessionStatus> { [ids[0]] = ProfileSessionStatus.Running, [ids[1]] = ProfileSessionStatus.Faulted };
        var view = new SidebarSessionView(id => statuses.GetValueOrDefault(id, ProfileSessionStatus.NotRunning),
            id => id == ids[0] ? SessionPresence.Visible : id == ids[1] ? SessionPresence.Visible : null,
            id => id == ids[0] ? "Position 2" : id == ids[1] ? "Position 3" : string.Empty,
            _ => SessionStartDecision.LimitReached, _ => true, 2, 2, ids[0], Counts(2, 1, faulted: 1, limit: 2));
        var model = new SidebarModel();
        model.RestoreCollapsed([LibraryRules.BuiltInGameId]);
        model.Refresh(library, view);

        SidebarGameRow alphaRow = model.GameRows.Single(row => row.GameId == alpha.Id);
        Check(alphaRow.Initials == "AQ" && alphaRow.ProfileCount == 3 && alphaRow.OpenCount == 2,
            "Game rows carry the monogram, the account count and the number of open browsers.");
        Check(!model.GameRows.Single(row => row.GameId == LibraryRules.BuiltInGameId).IsExpanded &&
              model.Rows.OfType<SidebarAccountRow>().All(row => row.GameId == alpha.Id),
            "Collapsed groups restored from UI preferences hide their accounts.");
        SidebarAccountRow crashed = model.Rows.OfType<SidebarAccountRow>().Single(row => row.ProfileId == ids[1]);
        SidebarAccountRow saved = model.Rows.OfType<SidebarAccountRow>().Single(row => row.ProfileId == ids[2]);
        Check(crashed.State == SidebarSessionState.Failed && crashed.IsFaulted && crashed.StatusLine.StartsWith("Browser stopped unexpectedly", StringComparison.Ordinal) && crashed.CanRetry,
            "A crashed browser's row reads 'Browser stopped unexpectedly' with Retry.");
        Check(saved.State == SidebarSessionState.Stopped && !saved.CanStart && saved.BlockedText.Contains('2') && saved.StatusLine == "Saved",
            "At the limit a saved account explains why it cannot start.");
        Check(model.Active == 2 && model.Limit == 2 && model.LimitReached &&
              model.Segments.Select(segment => segment.Kind).SequenceEqual([CapacitySegmentKind.Running, CapacitySegmentKind.Faulted]) &&
              model.CapacityDetail == "1 browser running · 1 stopped unexpectedly (slot held until repaired)" && model.RunningBrowsers == 1,
            "The capacity card separates occupied capacity (2 of 2) from running browsers (1).");

        UiText.Instance.Language = UiLanguage.Portuguese;
        model.Refresh(library, view);
        Check(saved.StatusLine == "Salva" && model.CapacityDetail.StartsWith("1 navegador em execução", StringComparison.Ordinal),
            "Refreshing after a language switch translates rows in place (same row objects, no rebuild).");
        UiText.Instance.Language = UiLanguage.English;
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
