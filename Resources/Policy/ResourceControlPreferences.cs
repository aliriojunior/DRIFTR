using System.Globalization;

namespace PokeQuad.Resources.Policy;

public enum MemoryBudgetKind { Automatic, Unlimited, Custom }

/// <summary>
/// Saved resource preferences. Version 2 (DRIFTR 2.1) is the first version in which Balanced and Conservative act on
/// live browsers, so a saved mode counts as the user's opt-in only from version 2 on: <see cref="FromVersion1"/> keeps the
/// budget and the emergency setting of a 2.0 file but resets its mode to Performance.
/// </summary>
public sealed record ResourceControlPreferences(int Version, PolicyMode Mode, MemoryBudgetKind Budget, decimal? CustomGiB, bool Disabled)
{
    public const int CurrentVersion = 2;
    public const int Version1 = 1;
    public const long BytesPerGiB = 1L << 30;
    public const decimal MinimumGiB = 0.5m;
    public const decimal MaximumGiB = 256m;
    public static ResourceControlPreferences Default { get; } = new(CurrentVersion, PolicyMode.Performance, MemoryBudgetKind.Automatic, null, false);
    public static IReadOnlyList<decimal> Presets { get; } = Array.AsReadOnly<decimal>([2, 3, 4, 6, 8, 12, 16, 24, 32]);

    public bool IsValid => Version == CurrentVersion && Enum.IsDefined(Mode) && Enum.IsDefined(Budget) &&
        (Budget == MemoryBudgetKind.Custom ? CustomGiB is decimal amount && IsValidGiB(amount) : CustomGiB is null);

    public long? BudgetBytes => IsValid && CustomGiB is decimal amount
        ? (long)decimal.Round(amount * BytesPerGiB, 0, MidpointRounding.AwayFromZero) : null;

    /// <summary>
    /// Upgrades a DRIFTR 2.0 (version 1) value. In 2.0 every mode was inactive, so choosing one was not consent to
    /// memory optimization: the mode becomes Performance. Budget and emergency disable are kept. Invalid input: null.
    /// </summary>
    public static ResourceControlPreferences? FromVersion1(ResourceControlPreferences value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Version != Version1) return null;
        ResourceControlPreferences upgraded = value with { Version = CurrentVersion, Mode = PolicyMode.Performance };
        return upgraded.IsValid ? upgraded : null;
    }

    public static bool IsValidGiB(decimal amount) =>
        amount is >= MinimumGiB and <= MaximumGiB && decimal.Round(amount, 2) == amount;

    public static bool TryParseGiB(string text, CultureInfo culture, out decimal amount) =>
        decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, culture, out amount) && IsValidGiB(amount);
}
