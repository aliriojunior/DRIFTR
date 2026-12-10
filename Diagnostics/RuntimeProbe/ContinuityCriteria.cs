// DRIFTR 2.0 Phase 5E.2: pure continuity analysis of the synthetic game page (no I/O, no clock, no WebView2).
// Compiled into the runtime probe and linked into the test project, so the criteria are unit-tested exactly as they
// are applied to runtime traces. The criteria and their thresholds are fixed here, before any benchmark is run
// (Experimental-WebView2-Memory-Optimization-v2.md §9); they are not tuned to results.

using System.Collections.Immutable;

namespace DriftrContinuity;

/// <summary>Display, memory target and placement of one observed session.</summary>
public enum ContinuityCondition
{
    /// <summary>A: shown in the layout, memory target Normal (reference).</summary>
    VisibleNormal,
    /// <summary>B: shown, memory target Low. Adapter characterization only; the policy never does this.</summary>
    VisibleLow,
    /// <summary>C: background (hidden by the layout), Normal: native Chromium hidden-page throttling only.</summary>
    BackgroundNormal,
    /// <summary>D: background, Low: the configuration a policy would actually produce.</summary>
    BackgroundLow
}

/// <summary>One server-authoritative step: sent by the server once per second; acknowledged from the page's message handler.</summary>
/// <param name="Sequence">1-based, consecutive per connection.</param>
/// <param name="SentMs">Server monotonic time the step was written to the socket.</param>
/// <param name="AckMs">Server monotonic time the acknowledgement arrived, or null when never acknowledged.</param>
/// <param name="ClientPerfMs">The page's performance.now() when its handler processed the step.</param>
/// <param name="ClientTicks">The page's own 1 s timer counter at that moment (client-side progress, event-reported).</param>
/// <param name="ClientProcessed">How many steps the page had processed, counted by the page.</param>
public sealed record StepRecord(long Sequence, double SentMs, double? AckMs, double? ClientPerfMs, long? ClientTicks, long? ClientProcessed);

/// <summary>A client heartbeat (timer-driven, 1 s) as the server received it.</summary>
public sealed record HeartbeatRecord(long Sequence, double ArrivalMs);

/// <summary>An HTTP request the page made. Message-triggered requests follow every fifth step; timer requests every 10 s.</summary>
public sealed record FetchRecord(bool MessageTriggered, double IssuedClientMs, double? LatencyMs, bool Succeeded);

/// <summary>One return to visibility: the first animation frame after visibilitychange, measured by the page.</summary>
public sealed record VisibilityRecovery(double FirstFrameMs);

/// <summary>Everything recorded for one session over one observation window.</summary>
public sealed record ContinuityTrace(
    string Workload,
    ContinuityCondition Condition,
    double WindowStartMs,
    double WindowEndMs,
    ImmutableArray<StepRecord> Steps,
    ImmutableArray<HeartbeatRecord> Heartbeats,
    ImmutableArray<FetchRecord> Fetches,
    ImmutableArray<VisibilityRecovery> Recoveries,
    int PageInstancesSeen,
    int BrowserInstancesSeen,
    int Connections,
    int UnexpectedCloses,
    bool CookieConsistent,
    bool StorageMarkersIntact,
    long ClientTicksAtStart,
    long ClientTicksAtEnd)
{
    public double WindowSeconds => (WindowEndMs - WindowStartMs) / 1000.0;
}

/// <summary>Fixed thresholds (pre-registered). Changing one requires a documented owner decision, never a result.</summary>
public static class ContinuityThresholds
{
    /// <summary>A step acknowledged later than this after it was sent is delayed (not lost).</summary>
    public const double DelayedAfterMs = 1000;
    /// <summary>A step never acknowledged by the end of the window plus this grace is lost.</summary>
    public const double LossGraceMs = 30_000;
    /// <summary>Connected but stalled: steps keep being sent for this long with no acknowledgement on an open socket.</summary>
    public const double StallMs = 5_000;
    /// <summary>C3: Low ack-latency p95 may exceed the matched Normal p95 by at most this.</summary>
    public const double AckP95MarginMs = 250;
    /// <summary>C4: Low client timer ticks must be at least this fraction of the matched Normal.</summary>
    public const double TimerRatio = 0.95;
    /// <summary>C5: |performance.now() − server time| drift per 600 s span.</summary>
    public const double DriftLimitMs = 1000;
    public const double DriftSpanMs = 600_000;
    /// <summary>Only promptly acknowledged steps serve as clock reference points.</summary>
    public const double DriftPointMaxLatencyMs = 100;
    /// <summary>C6: Low's longest heartbeat gap may exceed Normal's by at most this.</summary>
    public const double HeartbeatMarginMs = 5_000;
    /// <summary>C7: every HTTP request completes, within this limit.</summary>
    public const double FetchLimitMs = 2_000;
    /// <summary>C9: first frame after becoming visible.</summary>
    public const double FirstFrameLimitMs = 1_000;
    /// <summary>Server progress: at least this fraction of the window's seconds became steps.</summary>
    public const double ServerRateFloor = 0.98;
}

/// <summary>Per-trace measurements (no comparison).</summary>
public sealed record ContinuityMetrics(
    string Workload, ContinuityCondition Condition, double WindowSeconds,
    long StepsSent, long StepsAcked, long StepsDelayed, long StepsLost, long SequenceGaps, long Reorders,
    double? AckMedianMs, double? AckP95Ms, double? AckMaxMs,
    int Stalls, double LongestStallMs,
    long ClientTicks, double ClientTickRate, long ClientProcessedAtEnd,
    double? MaxDriftPer600sMs, bool DriftEvaluatedDirectly,
    long Heartbeats, double? MaxHeartbeatGapMs,
    int Fetches, int FetchFailures, double? FetchMaxMs, double? MessageFetchMaxMs,
    double? FirstFrameMaxMs, int PageInstances, int BrowserInstances, int Connections, int UnexpectedCloses,
    bool CookieConsistent, bool StorageMarkersIntact);

public sealed record CriterionResult(string Id, string Title, bool? Passed, string Detail)
{
    /// <summary>Null = not applicable to this comparison (never counted as a pass).</summary>
    public static CriterionResult NotApplicable(string id, string title, string why) => new(id, title, null, why);
}

public static class ContinuityAnalyzer
{
    public static ContinuityMetrics Measure(ContinuityTrace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        StepRecord[] steps = trace.Steps.Where(step => step.SentMs >= trace.WindowStartMs && step.SentMs <= trace.WindowEndMs)
            .OrderBy(step => step.Sequence).ToArray();
        long gaps = 0;
        for (int index = 1; index < steps.Length; index++)
            if (steps[index].Sequence != steps[index - 1].Sequence + 1) gaps += steps[index].Sequence - steps[index - 1].Sequence - 1;
        double lossDeadline = trace.WindowEndMs + ContinuityThresholds.LossGraceMs;
        StepRecord[] acked = steps.Where(step => step.AckMs is double ack && ack <= lossDeadline).ToArray();
        double[] latencies = acked.Select(step => step.AckMs!.Value - step.SentMs).Order().ToArray();
        long delayed = latencies.LongCount(latency => latency > ContinuityThresholds.DelayedAfterMs);
        long lost = steps.Length - acked.Length;
        // Reorder: an acknowledgement arriving before the acknowledgement of an earlier step.
        long reorders = 0;
        double lastAck = double.MinValue;
        foreach (StepRecord step in acked)
        {
            if (step.AckMs!.Value < lastAck) reorders++;
            lastAck = Math.Max(lastAck, step.AckMs!.Value);
        }
        (int stalls, double longestStall) = Stalls(steps, trace.WindowEndMs);
        long ticks = Math.Max(0, trace.ClientTicksAtEnd - trace.ClientTicksAtStart);
        long processed = acked.Select(step => step.ClientProcessed ?? 0).DefaultIfEmpty(0).Max();
        (double? drift, bool direct) = Drift(acked, trace.WindowEndMs - trace.WindowStartMs);
        HeartbeatRecord[] beats = trace.Heartbeats.Where(beat => beat.ArrivalMs >= trace.WindowStartMs && beat.ArrivalMs <= trace.WindowEndMs)
            .OrderBy(beat => beat.ArrivalMs).ToArray();
        double? maxGap = null;
        if (beats.Length > 0)
        {
            // Edges count: a window without any heartbeat for its first or last stretch is a gap as well.
            double previous = trace.WindowStartMs, gap = 0;
            foreach (HeartbeatRecord beat in beats) { gap = Math.Max(gap, beat.ArrivalMs - previous); previous = beat.ArrivalMs; }
            maxGap = Math.Max(gap, trace.WindowEndMs - previous);
        }
        else if (trace.WindowEndMs > trace.WindowStartMs) maxGap = trace.WindowEndMs - trace.WindowStartMs;
        FetchRecord[] fetches = trace.Fetches.ToArray();
        int failures = fetches.Count(fetch => !fetch.Succeeded || fetch.LatencyMs is null);
        double? fetchMax = MaxOrNull(fetches.Where(fetch => fetch.LatencyMs is not null).Select(fetch => fetch.LatencyMs!.Value));
        double? messageMax = MaxOrNull(fetches.Where(fetch => fetch.MessageTriggered && fetch.LatencyMs is not null).Select(fetch => fetch.LatencyMs!.Value));
        double? frame = trace.Recoveries.IsDefaultOrEmpty ? null : trace.Recoveries.Max(recovery => recovery.FirstFrameMs);
        return new ContinuityMetrics(trace.Workload, trace.Condition, Math.Round(trace.WindowSeconds, 1),
            steps.Length, acked.Length, delayed, lost, gaps, reorders,
            Percentile(latencies, 0.5), Percentile(latencies, 0.95), latencies.Length == 0 ? null : latencies[^1],
            stalls, longestStall, ticks, trace.WindowSeconds > 0 ? ticks / trace.WindowSeconds : 0, processed,
            drift, direct, beats.Length, maxGap, fetches.Length, failures, fetchMax, messageMax, frame,
            trace.PageInstancesSeen, trace.BrowserInstancesSeen, trace.Connections, trace.UnexpectedCloses,
            trace.CookieConsistent, trace.StorageMarkersIntact);
    }

    /// <summary>
    /// Connected but stalled: a stretch of at least <see cref="ContinuityThresholds.StallMs"/> during which the server
    /// kept sending steps but no step sent in it was acknowledged until after the stretch (the socket stayed open,
    /// so a connected socket alone proves nothing).
    /// </summary>
    internal static (int Count, double Longest) Stalls(IReadOnlyList<StepRecord> steps, double windowEndMs)
    {
        int count = 0;
        double longest = 0;
        double? stallStart = null;
        foreach (StepRecord step in steps)
        {
            bool prompt = step.AckMs is double ack && ack - step.SentMs <= ContinuityThresholds.DelayedAfterMs;
            if (prompt)
            {
                if (stallStart is double start)
                {
                    double length = step.SentMs - start;
                    if (length >= ContinuityThresholds.StallMs) { count++; longest = Math.Max(longest, length); }
                }
                stallStart = null;
            }
            else stallStart ??= step.SentMs;
        }
        if (stallStart is double open)
        {
            double length = windowEndMs - open;
            if (length >= ContinuityThresholds.StallMs) { count++; longest = Math.Max(longest, length); }
        }
        return (count, longest);
    }

    /// <summary>
    /// Largest |Δ performance.now() − Δ server time| over any 600 s span of acknowledged steps. Evaluated directly only
    /// when the window is at least 600 s long; shorter windows report the scaled rate and say so.
    /// </summary>
    internal static (double? DriftMs, bool Direct) Drift(IReadOnlyList<StepRecord> acked, double windowMs)
    {
        // Reference points: steps acknowledged within DriftPointMaxLatencyMs. The page processed such a step between
        // the server's send and the acknowledgement's arrival, so using the arrival time bounds the error per span by
        // twice that latency (≤ 200 ms), well inside the 1 s limit.
        StepRecord[] points = acked.Where(step => step.ClientPerfMs is not null && step.AckMs is double ack &&
                                                  ack - step.SentMs <= ContinuityThresholds.DriftPointMaxLatencyMs).ToArray();
        if (points.Length < 2) return (null, false);
        static double SpanDrift(StepRecord a, StepRecord b) =>
            Math.Abs((b.ClientPerfMs!.Value - a.ClientPerfMs!.Value) - (b.AckMs!.Value - a.AckMs!.Value));
        if (windowMs + 1e-6 >= ContinuityThresholds.DriftSpanMs)
        {
            // Direct: every pair of reference points up to 600 s apart (two-pointer: the longest span from each start).
            double worst = 0;
            int j = 0;
            for (int i = 0; i < points.Length; i++)
            {
                if (j < i) j = i;
                while (j + 1 < points.Length && points[j + 1].AckMs!.Value - points[i].AckMs!.Value <= ContinuityThresholds.DriftSpanMs) j++;
                if (j > i) worst = Math.Max(worst, SpanDrift(points[i], points[j]));
            }
            return (worst, true);
        }
        StepRecord first = points[0], last = points[^1];
        double span = last.AckMs!.Value - first.AckMs!.Value;
        if (span <= 0) return (null, false);
        return (SpanDrift(first, last) * ContinuityThresholds.DriftSpanMs / span, false);
    }

    private static double? MaxOrNull(IEnumerable<double> values)
    {
        double? max = null;
        foreach (double value in values) max = max is double m ? Math.Max(m, value) : value;
        return max;
    }

    internal static double? Percentile(IReadOnlyList<double> sorted, double fraction)
    {
        if (sorted.Count == 0) return null;
        // Nearest-rank (inclusive): deterministic and conservative for small samples.
        int rank = (int)Math.Ceiling(fraction * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    /// <summary>Absolute criteria for one trace (C1, C2, C5, C7, C8, C9 and the two progress checks).</summary>
    public static ImmutableArray<CriterionResult> Absolute(ContinuityMetrics m)
    {
        var results = ImmutableArray.CreateBuilder<CriterionResult>();
        results.Add(new("C1", "No reload, no replacement page or browser instance",
            m.PageInstances == 1 && m.BrowserInstances == 1,
            $"page instances {m.PageInstances}, browser instances {m.BrowserInstances}"));
        results.Add(new("C2", "Every WebSocket message accounted for",
            m.StepsLost == 0 && m.SequenceGaps == 0 && m.Reorders == 0 && m.UnexpectedCloses == 0,
            $"sent {m.StepsSent}, acknowledged {m.StepsAcked} ({m.StepsDelayed} delayed > 1 s), lost {m.StepsLost}, gaps {m.SequenceGaps}, reorders {m.Reorders}, unexpected closes {m.UnexpectedCloses}"));
        results.Add(m.MaxDriftPer600sMs is double drift
            ? new("C5", "Clock drift ≤ 1 s per 10 min", drift <= ContinuityThresholds.DriftLimitMs,
                $"{(m.DriftEvaluatedDirectly ? "direct 600 s spans" : "SCALED (window < 600 s)")}: {drift:0} ms")
            : CriterionResult.NotApplicable("C5", "Clock drift ≤ 1 s per 10 min", "fewer than two acknowledged steps"));
        results.Add(new("C7", "HTTP requests complete within 2 s",
            m.Fetches > 0 && m.FetchFailures == 0 && (m.FetchMaxMs ?? double.MaxValue) <= ContinuityThresholds.FetchLimitMs,
            $"{m.Fetches} requests, {m.FetchFailures} failed or unfinished, slowest {m.FetchMaxMs:0} ms (message-triggered {m.MessageFetchMaxMs:0} ms)"));
        results.Add(new("C8", "Cookies and storage markers unchanged", m.CookieConsistent && m.StorageMarkersIntact,
            $"cookie consistent {m.CookieConsistent}, storage markers intact {m.StorageMarkersIntact}"));
        results.Add(m.FirstFrameMaxMs is double frame
            ? new("C9", "First frame ≤ 1 s after becoming visible, no reconnect",
                frame <= ContinuityThresholds.FirstFrameLimitMs && m.Connections == 1,
                $"first frame {frame:0} ms, connections {m.Connections}")
            : CriterionResult.NotApplicable("C9", "First frame ≤ 1 s after becoming visible, no reconnect", "no return to visibility in this window"));
        // Independent progress checks (pre-registered): a connected socket is never enough.
        double expected = m.WindowSeconds;
        results.Add(new("SP", "Server-authoritative progress: the server advanced and the page processed every step",
            m.StepsSent >= Math.Floor(expected * ContinuityThresholds.ServerRateFloor) - 1 && m.StepsLost == 0 &&
            m.ClientProcessedAtEnd >= m.StepsAcked && m.Stalls == 0,
            $"{m.StepsSent} steps in {expected:0} s, page processed {m.ClientProcessedAtEnd}, stalls {m.Stalls} (longest {m.LongestStallMs:0} ms)"));
        results.Add(new("CP", "Client-side progress: the page's own timer advanced",
            m.ClientTicks > 0, $"{m.ClientTicks} timer ticks ({m.ClientTickRate:0.000}/s)"));
        return results.ToImmutable();
    }

    /// <summary>Matched Low-versus-Normal criteria (C3, C4, C6) for one pair of the same workload, placement and window length.</summary>
    public static ImmutableArray<CriterionResult> Compare(ContinuityMetrics normal, ContinuityMetrics low)
    {
        if (normal.Workload != low.Workload) throw new ArgumentException("Only the same workload can be compared.");
        bool background = normal.Condition == ContinuityCondition.BackgroundNormal && low.Condition == ContinuityCondition.BackgroundLow;
        bool visible = normal.Condition == ContinuityCondition.VisibleNormal && low.Condition == ContinuityCondition.VisibleLow;
        if (!background && !visible) throw new ArgumentException("Compare A with B or C with D.");
        if (Math.Abs(normal.WindowSeconds - low.WindowSeconds) > Math.Max(5, 0.05 * normal.WindowSeconds))
            throw new ArgumentException("Matched windows must have the same length.");
        var results = ImmutableArray.CreateBuilder<CriterionResult>();
        results.Add(normal.AckP95Ms is double np && low.AckP95Ms is double lp
            ? new("C3", "Ack delay under Low ≤ matched Normal + 250 ms (p95, nearest rank)", lp - np <= ContinuityThresholds.AckP95MarginMs,
                $"p95 Normal {np:0} ms, Low {lp:0} ms, difference {lp - np:+0;-0;0} ms; median {normal.AckMedianMs:0} → {low.AckMedianMs:0} ms")
            : new("C3", "Ack delay under Low ≤ matched Normal + 250 ms (p95, nearest rank)", false, "no acknowledged steps"));
        results.Add(normal.ClientTicks > 0
            ? new("C4", "Client timers under Low ≥ 95 % of matched Normal", low.ClientTicks >= ContinuityThresholds.TimerRatio * normal.ClientTicks,
                $"ticks Normal {normal.ClientTicks}, Low {low.ClientTicks} ({(double)low.ClientTicks / normal.ClientTicks:P1})")
            : new("C4", "Client timers under Low ≥ 95 % of matched Normal", false, "the matched Normal page made no timer progress"));
        results.Add(normal.MaxHeartbeatGapMs is double ng && low.MaxHeartbeatGapMs is double lg
            ? new("C6", "Longest heartbeat gap under Low ≤ Normal + 5 s", lg <= ng + ContinuityThresholds.HeartbeatMarginMs,
                $"Normal {ng:0} ms, Low {lg:0} ms")
            : new("C6", "Longest heartbeat gap under Low ≤ Normal + 5 s", false, "missing heartbeat data"));
        return results.ToImmutable();
    }
}
