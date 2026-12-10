using System.Globalization;

namespace PokeQuad.Resources.Policy;

public enum MemoryBudgetKind { Automatic, Unlimited, Custom }

public sealed record ResourceControlPreferences(int Version, PolicyMode Mode, MemoryBudgetKind Budget, decimal? CustomGiB, bool Disabled)
{
    public const int CurrentVersion = 1;
    public const long BytesPerGiB = 1L << 30;
    public const decimal MinimumGiB = 0.5m;
    public const decimal MaximumGiB = 256m;
    public static ResourceControlPreferences Default { get; } = new(CurrentVersion, PolicyMode.Performance, MemoryBudgetKind.Automatic, null, false);
    public static IReadOnlyList<decimal> Presets { get; } = Array.AsReadOnly<decimal>([2, 3, 4, 6, 8, 12, 16, 24, 32]);

    public bool IsValid => Version == CurrentVersion && Enum.IsDefined(Mode) && Enum.IsDefined(Budget) &&
        (Budget == MemoryBudgetKind.Custom ? CustomGiB is decimal amount && IsValidGiB(amount) : CustomGiB is null);

    public long? BudgetBytes => IsValid && CustomGiB is decimal amount
        ? (long)decimal.Round(amount * BytesPerGiB, 0, MidpointRounding.AwayFromZero) : null;

    public static bool IsValidGiB(decimal amount) =>
        amount is >= MinimumGiB and <= MaximumGiB && decimal.Round(amount, 2) == amount;

    public static bool TryParseGiB(string text, CultureInfo culture, out decimal amount) =>
        decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, culture, out amount) && IsValidGiB(amount);
}
