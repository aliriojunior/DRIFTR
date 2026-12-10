namespace PokeQuad.Resources;

public enum MemoryBudgetPreset
{
    Gb2,
    Gb3,
    Gb4,
    Gb6,
    Gb8,
    Gb12,
    Gb16,
    Unlimited,
    Automatic
}

public enum BudgetStatus
{
    Normal,
    Approaching,
    Exceeded,
    // Windows itself is short of memory, whatever DRIFTR's budget says.
    SystemPressure
}

public enum RecommendationKind
{
    // Reversible and invisible to games, for example a lower memory target for hidden sessions. Never applied by the policy.
    SafeOptimization,
    // Changes what runs (for example putting a background session to sleep). Only ever offered for the user to confirm.
    UserConfirmedAction
}

public sealed record BudgetRecommendation(RecommendationKind Kind, string Code);

/// <summary>One sample as the policy sees it: DRIFTR's total private commit and the OS pressure signal.</summary>
public sealed record BudgetSample(DateTimeOffset At, long PrivateCommitBytes, MemoryPressure Pressure);

/// <summary>What the policy needs to know about the sessions to word its advice.</summary>
public sealed record BudgetContext(int BackgroundSessions, int VisibleSessions, bool HiddenSessionsAlreadyLow);

/// <summary>The policy's memory between evaluations. Start from <see cref="Initial"/>.</summary>
public sealed record MemoryBudgetState(
    BudgetStatus Status,
    DateTimeOffset? Since,
    BudgetStatus? Candidate,
    DateTimeOffset? CandidateSince,
    DateTimeOffset? LastNotifiedAt,
    BudgetStatus? LastNotifiedStatus)
{
    public static MemoryBudgetState Initial { get; } = new(BudgetStatus.Normal, null, null, null, null, null);
}

public sealed record BudgetEvaluation(
    MemoryBudgetState State,
    BudgetStatus Status,
    // True when the UI should tell the user now (status rose, or the cooldown passed).
    bool Notify,
    long? MedianCommitBytes,
    long? BudgetBytes,
    double? FractionOfBudget,
    IReadOnlyList<BudgetRecommendation> Recommendations,
    string Basis);

public sealed record MemoryBudgetOptions
{
    public TimeSpan Window { get; init; } = TimeSpan.FromSeconds(60);
    public double ApproachingEnter { get; init; } = 0.85;
    public double ApproachingExit { get; init; } = 0.80;
    public double ExceededEnter { get; init; } = 1.00;
    public double ExceededExit { get; init; } = 0.95;
    // A new status must hold this long before it is adopted (both directions), so brief spikes are ignored.
    public TimeSpan Dwell { get; init; } = TimeSpan.FromSeconds(30);
    // The same status is not announced again within this period.
    public TimeSpan Cooldown { get; init; } = TimeSpan.FromMinutes(10);
    public int MinimumSamples { get; init; } = 3;
}

/// <summary>
/// Pure soft-budget policy. Input: recent samples, the budget and the previous state. Output: a status, whether to
/// notify, and recommendations. It never suspends, closes, reloads, disconnects or trims anything, and it applies
/// no optimisation itself. The budget metric is private commit (memory Windows has promised DRIFTR, in RAM or the
/// page file), compared as a median over <see cref="MemoryBudgetOptions.Window"/>.
/// </summary>
public sealed class MemoryBudgetPolicy(MemoryBudgetOptions? options = null)
{
    private const long GiB = 1L << 30;
    private static readonly (MemoryBudgetPreset Preset, long Bytes)[] Fixed =
    [
        (MemoryBudgetPreset.Gb2, 2 * GiB), (MemoryBudgetPreset.Gb3, 3 * GiB), (MemoryBudgetPreset.Gb4, 4 * GiB),
        (MemoryBudgetPreset.Gb6, 6 * GiB), (MemoryBudgetPreset.Gb8, 8 * GiB), (MemoryBudgetPreset.Gb12, 12 * GiB),
        (MemoryBudgetPreset.Gb16, 16 * GiB)
    ];

    public MemoryBudgetOptions Options { get; } = options ?? new MemoryBudgetOptions();

    /// <summary>
    /// Bytes for a preset; null for Unlimited. Automatic picks the largest fixed preset not above a quarter of
    /// physical RAM (at least 2 GB), so DRIFTR leaves most of the machine to everything else.
    /// </summary>
    public static long? Resolve(MemoryBudgetPreset preset, long totalPhysicalBytes)
    {
        if (preset == MemoryBudgetPreset.Unlimited) return null;
        if (preset == MemoryBudgetPreset.Automatic) preset = RecommendPreset(totalPhysicalBytes);
        return Fixed.First(item => item.Preset == preset).Bytes;
    }

    public static MemoryBudgetPreset RecommendPreset(long totalPhysicalBytes)
    {
        long quarter = Math.Max(0, totalPhysicalBytes) / 4;
        MemoryBudgetPreset best = MemoryBudgetPreset.Gb2;
        foreach (var item in Fixed)
            if (item.Bytes <= quarter) best = item.Preset;
        return best;
    }

    public BudgetEvaluation Evaluate(MemoryBudgetState state, IReadOnlyList<BudgetSample> samples, long? budgetBytes,
        BudgetContext context, DateTimeOffset now)
    {
        BudgetSample[] window = samples.Where(sample => sample.At > now - Options.Window && sample.At <= now)
            .OrderBy(sample => sample.At).ToArray();
        if (window.Length < Options.MinimumSamples)
            return new BudgetEvaluation(state, state.Status, false, null, budgetBytes, null, [], "insufficient samples");

        long median = Median(window.Select(sample => sample.PrivateCommitBytes).ToArray());
        double? fraction = budgetBytes is long budget && budget > 0 ? (double)median / budget : null;
        // OS pressure counts only when most of the window agrees, so one bad sample does not raise it.
        bool pressure = window.Count(sample => sample.Pressure == MemoryPressure.High) * 2 > window.Length;

        BudgetStatus target = pressure ? BudgetStatus.SystemPressure : Classify(state.Status, fraction);
        MemoryBudgetState next = Advance(state, target, now);
        bool notify = next.Status != BudgetStatus.Normal &&
                      (next.LastNotifiedStatus is null || Rank(next.Status) > Rank(next.LastNotifiedStatus.Value) ||
                       next.LastNotifiedAt is null || now - next.LastNotifiedAt.Value >= Options.Cooldown);
        if (notify) next = next with { LastNotifiedAt = now, LastNotifiedStatus = next.Status };
        if (next.Status == BudgetStatus.Normal) next = next with { LastNotifiedStatus = null };

        string basis = $"median private commit over {window.Length} samples in {Options.Window.TotalSeconds:0} s";
        return new BudgetEvaluation(next, next.Status, notify, median, budgetBytes, fraction,
            Recommend(next.Status, context), basis);
    }

    private BudgetStatus Classify(BudgetStatus current, double? fraction)
    {
        if (fraction is not double value) return BudgetStatus.Normal; // Unlimited
        // Hysteresis: entering a level needs the higher threshold, leaving it needs the lower one.
        if (value >= Options.ExceededEnter || (current == BudgetStatus.Exceeded && value >= Options.ExceededExit))
            return BudgetStatus.Exceeded;
        if (value >= Options.ApproachingEnter ||
            (current is BudgetStatus.Approaching or BudgetStatus.Exceeded && value >= Options.ApproachingExit))
            return BudgetStatus.Approaching;
        return BudgetStatus.Normal;
    }

    private MemoryBudgetState Advance(MemoryBudgetState state, BudgetStatus target, DateTimeOffset now)
    {
        if (target == state.Status) return state with { Candidate = null, CandidateSince = null };
        if (state.Candidate != target) return state with { Candidate = target, CandidateSince = now };
        if (now - state.CandidateSince!.Value < Options.Dwell) return state;
        return state with { Status = target, Since = now, Candidate = null, CandidateSince = null };
    }

    private static IReadOnlyList<BudgetRecommendation> Recommend(BudgetStatus status, BudgetContext context)
    {
        var advice = new List<BudgetRecommendation>();
        if (status == BudgetStatus.Normal) return advice;
        if (context.BackgroundSessions > 0 && !context.HiddenSessionsAlreadyLow)
            advice.Add(new BudgetRecommendation(RecommendationKind.SafeOptimization, "lower-memory-target-for-hidden-sessions"));
        if (status is BudgetStatus.Exceeded or BudgetStatus.SystemPressure)
        {
            advice.Add(new BudgetRecommendation(RecommendationKind.UserConfirmedAction,
                context.BackgroundSessions > 0 ? "sleep-a-background-session" : "close-or-sleep-a-session"));
        }
        if (status == BudgetStatus.SystemPressure)
            advice.Add(new BudgetRecommendation(RecommendationKind.UserConfirmedAction, "close-other-applications"));
        return advice;
    }

    private static int Rank(BudgetStatus status) => status switch
    {
        BudgetStatus.Normal => 0,
        BudgetStatus.Approaching => 1,
        BudgetStatus.Exceeded => 2,
        _ => 3
    };

    private static long Median(long[] values)
    {
        Array.Sort(values);
        int middle = values.Length / 2;
        return values.Length % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }
}
