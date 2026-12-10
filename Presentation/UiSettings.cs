using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PokeQuad.Resources.Policy;

namespace PokeQuad.Presentation;

public enum SidebarMode
{
    /// <summary>Full Game Library with names, states and actions.</summary>
    Expanded,
    /// <summary>A narrow rail of game icons; nothing about sessions changes.</summary>
    Rail,
    /// <summary>No sidebar: maximum space for browsers.</summary>
    Hidden
}

/// <summary>How much room each Game Library row takes. Presentation only; no browser is touched.</summary>
public enum SidebarDensity
{
    /// <summary>Two-line rows: name and status line, larger game tiles.</summary>
    Comfortable,
    /// <summary>Single-line rows (the status stays in the dot, tooltip and accessible name) and smaller tiles.</summary>
    Compact
}

/// <summary>
/// Presentation preferences only (how DRIFTR looks), kept in <c>ui-settings.json</c>, separate from the 1.x
/// <c>settings.json</c> and from the game library. Nothing here affects sessions, profiles, licensing or layouts of
/// browsers; losing this file only resets the look. Workspace persistence and start-up restoration are not stored
/// here (they belong to the workspace foundation).
/// </summary>
public sealed record UiSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public double SidebarWidth { get; init; } = SidebarLayout.DefaultWidth;
    public SidebarMode SidebarMode { get; init; } = SidebarMode.Expanded;
    public UiLanguage Language { get; init; } = UiLanguage.English;
    public bool ResourceDetailsExpanded { get; init; } = true;
    /// <summary>Row density of the Game Library. Added in schema 1 as an optional field: older files read as Comfortable.</summary>
    public SidebarDensity SidebarDensity { get; init; } = SidebarDensity.Comfortable;
    /// <summary>Game ids whose group is collapsed in the sidebar. Ids only, never names.</summary>
    public string[] CollapsedGameIds { get; init; } = [];

    // A missing versioned record is an unconfirmed legacy preference. The library's old mode and budget are inert.
    [JsonConverter(typeof(ResourceControlSettingsConverter))]
    public ResourceControlPreferences ResourceControls { get; init; } = ResourceControlPreferences.Default;

    public static UiSettings Default { get; } = new();

    /// <summary>Clamps every value into its valid range; unknown enum values fall back to defaults.</summary>
    public UiSettings Normalize() => this with
    {
        SchemaVersion = CurrentSchemaVersion,
        SidebarWidth = SidebarLayout.ClampWidth(SidebarWidth),
        SidebarMode = Enum.IsDefined(SidebarMode) ? SidebarMode : SidebarMode.Expanded,
        Language = Enum.IsDefined(Language) ? Language : UiLanguage.English,
        SidebarDensity = Enum.IsDefined(SidebarDensity) ? SidebarDensity : SidebarDensity.Comfortable,
        ResourceControls = ResourceControls is { IsValid: true } ? ResourceControls : ResourceControlPreferences.Default,
        CollapsedGameIds = (CollapsedGameIds ?? [])
            .Where(Library.LibraryRules.IsValidId)
            .Distinct(StringComparer.Ordinal)
            .Take(512)
            .ToArray()
    };

    public bool SameAs(UiSettings other) =>
        SchemaVersion == other.SchemaVersion && SidebarWidth.Equals(other.SidebarWidth) && SidebarMode == other.SidebarMode &&
        Language == other.Language && ResourceDetailsExpanded == other.ResourceDetailsExpanded && SidebarDensity == other.SidebarDensity &&
        ResourceControls == other.ResourceControls && CollapsedGameIds.SequenceEqual(other.CollapsedGameIds, StringComparer.Ordinal);
}

/// <summary>
/// Reads and writes <see cref="UiSettings"/>. Loading never throws: a missing, damaged or newer file gives defaults
/// (a damaged file is left in place and only replaced by the next successful save; a newer one is never
/// overwritten). Saving writes a temporary file and swaps it in, so a crash leaves the old or the new file.
/// </summary>
public sealed class UiSettingsStore
{
    public const string FileName = "ui-settings.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private bool _readOnly;

    public UiSettingsStore(string directory)
    {
        Directory = Path.GetFullPath(directory);
        FilePath = Path.Combine(Directory, FileName);
    }

    public string Directory { get; }
    public string FilePath { get; }
    public bool IsReadOnly => _readOnly;

    public UiSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return UiSettings.Default;
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(FilePath, Encoding.UTF8), new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return UiSettings.Default;
            if (document.RootElement.TryGetProperty(nameof(UiSettings.SchemaVersion), out JsonElement version) &&
                version.TryGetInt32(out int schema) && schema > UiSettings.CurrentSchemaVersion)
            {
                _readOnly = true; // written by a newer DRIFTR: use defaults, never overwrite it
                return UiSettings.Default;
            }
            UiSettings? settings = document.RootElement.Deserialize<UiSettings>(Json);
            return (settings ?? UiSettings.Default).Normalize();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
                                              NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return UiSettings.Default;
        }
    }

    /// <summary>Saves normalised settings. Returns false (and keeps the old file) if it cannot be written.</summary>
    public bool Save(UiSettings settings)
    {
        if (_readOnly) return false;
        string temporary = Path.Combine(Directory, $"{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings.Normalize(), Json));
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null, ignoreMetadataErrors: true);
            else File.Move(temporary, FilePath);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

/// <summary>Sidebar sizing rules. Pure arithmetic: changing the sidebar never touches a browser session.</summary>
public static class SidebarLayout
{
    public const double MinimumWidth = 232;
    public const double MaximumWidth = 440;
    public const double DefaultWidth = 280;
    public const double RailWidth = 60;
    /// <summary>The browsers always keep at least this share of the window next to an expanded sidebar.</summary>
    public const double MinimumBrowserShare = 0.55;

    public static double ClampWidth(double width) =>
        double.IsFinite(width) ? Math.Round(Math.Clamp(width, MinimumWidth, MaximumWidth)) : DefaultWidth;

    /// <summary>The widest sidebar a window of this width allows (never below the minimum).</summary>
    public static double MaximumFor(double windowWidth) =>
        double.IsFinite(windowWidth) && windowWidth > 0
            ? Math.Max(MinimumWidth, Math.Min(MaximumWidth, Math.Floor(windowWidth * (1 - MinimumBrowserShare) + 1e-6)))
            : MaximumWidth;

    public static double ColumnWidth(SidebarMode mode, double expandedWidth, double windowWidth) => mode switch
    {
        SidebarMode.Expanded => Math.Min(ClampWidth(expandedWidth), MaximumFor(windowWidth)),
        SidebarMode.Rail => RailWidth,
        _ => 0
    };

    /// <summary>Below this window width an expanded sidebar is shown as the icon rail (the saved preference is kept).</summary>
    public const double CompactWindowWidth = 960;

    public static bool IsCompact(double windowWidth) => double.IsFinite(windowWidth) && windowWidth > 0 && windowWidth < CompactWindowWidth;

    /// <summary>
    /// The sidebar toggle at a window width: expanded ⇄ icons normally; in a compact window (where the library is
    /// always shown as icons) it switches between icons and hidden.
    /// </summary>
    public static SidebarMode ToggleFor(SidebarMode preferred, double windowWidth) =>
        IsCompact(windowWidth)
            ? EffectiveMode(preferred, windowWidth) == SidebarMode.Hidden ? SidebarMode.Expanded : SidebarMode.Hidden
            : Toggle(preferred);

    /// <summary>What is shown for a preference at a window width. Compact windows show the rail instead of the full library.</summary>
    public static SidebarMode EffectiveMode(SidebarMode preferred, double windowWidth) =>
        preferred == SidebarMode.Expanded && IsCompact(windowWidth)
            ? SidebarMode.Rail
            : preferred;

    /// <summary>The top bar's sidebar button: expanded ⇄ icons; a hidden sidebar comes back expanded.</summary>
    public static SidebarMode Toggle(SidebarMode mode) => mode == SidebarMode.Expanded ? SidebarMode.Rail : SidebarMode.Expanded;

    /// <summary>Ctrl+B: show or hide the sidebar completely.</summary>
    public static SidebarMode ToggleHidden(SidebarMode mode) => mode == SidebarMode.Hidden ? SidebarMode.Expanded : SidebarMode.Hidden;
}
