namespace PokeQuad.Resources.Policy;

/// <summary>
/// Balanced's physical-pressure episode (O1-O4). Deterministic and driven only by monotonic times passed in:
/// <list type="bullet">
/// <item>An episode <b>starts</b> after continuous Elevated readings for <see cref="ResourcePolicyParameters.PressureSustain"/>.
/// "Continuous" means consecutive fresh readings, each no more than <see cref="ResourcePolicyParameters.ObservationMaxAge"/>
/// after the previous one; any Band, Normal or Unknown reading, or a gap, restarts the run.</item>
/// <item>An episode <b>ends</b> after continuous confirmed-Normal readings (below the recovery threshold) for
/// <see cref="ResourcePolicyParameters.RecoveryHysteresis"/>. Band, Elevated and Unknown readings keep the episode active and restart that run.</item>
/// <item><b>Unknown</b> (no reading, a reading without physical telemetry, or the last reading older than the maximum
/// age) never starts or ends an episode by recovery. An episode that stays continuously Unknown for
/// <see cref="ResourcePolicyParameters.UnknownPressureGrace"/> ends with UnknownPressureGraceExpired. Staleness counts from
/// the moment the last reading became stale, not from when it was noticed.</item>
/// </list>
/// </summary>
internal sealed class PressureTracker(ResourcePolicyParameters parameters)
{
    private TimeSpan? _lastKnownAt;
    private PhysicalPressureLevel _level = PhysicalPressureLevel.Unknown;
    private TimeSpan? _elevatedSince;
    private TimeSpan? _normalSince;
    private TimeSpan? _unknownSince;
    private bool _commitPressure;

    public bool EpisodeActive { get; private set; }
    /// <summary>Why the last episode ended (PressureRecovered or UnknownPressureGraceExpired).</summary>
    public PolicyReason LastExit { get; private set; } = PolicyReason.None;
    public PhysicalPressureLevel Level => _level;
    public bool Known => _level != PhysicalPressureLevel.Unknown;
    public bool CommitWarning => _commitPressure && _level != PhysicalPressureLevel.Elevated;

    public bool HasSustainedElevation(TimeSpan now) => _level == PhysicalPressureLevel.Elevated &&
        _elevatedSince is TimeSpan elevated && now - elevated >= parameters.PressureSustain &&
        _lastKnownAt is TimeSpan last && now - last <= parameters.ObservationMaxAge;

    public void Observe(PhysicalPressureLevel level, bool commitPressure, TimeSpan now)
    {
        Expire(now);
        _commitPressure = commitPressure;
        if (level == PhysicalPressureLevel.Unknown)
        {
            MarkUnknown(now);
            return;
        }
        bool continuous = _level != PhysicalPressureLevel.Unknown && _lastKnownAt is TimeSpan last &&
                          now - last <= parameters.ObservationMaxAge;
        switch (level)
        {
            case PhysicalPressureLevel.Elevated:
                _normalSince = null;
                if (!(continuous && _level == PhysicalPressureLevel.Elevated && _elevatedSince is not null)) _elevatedSince = now;
                break;
            case PhysicalPressureLevel.Normal:
                _elevatedSince = null;
                if (!(continuous && _level == PhysicalPressureLevel.Normal && _normalSince is not null)) _normalSince = now;
                break;
            default:
                _elevatedSince = null;
                _normalSince = null;
                break;
        }
        _unknownSince = null;
        _level = level;
        _lastKnownAt = now;
    }

    public void Reset()
    {
        _lastKnownAt = _elevatedSince = _normalSince = _unknownSince = null;
        _level = PhysicalPressureLevel.Unknown;
        _commitPressure = false;
        EpisodeActive = false;
        LastExit = PolicyReason.None;
    }

    /// <summary>Wall-clock step back accepted as a discontinuity: every run must be proven again.</summary>
    public void ResetEvidence()
    {
        _elevatedSince = null;
        _normalSince = null;
    }

    /// <summary>Advances staleness and the episode. Returns the transition, if any.</summary>
    public PolicyReason Advance(TimeSpan now)
    {
        Expire(now);
        if (!EpisodeActive && _level == PhysicalPressureLevel.Elevated && _elevatedSince is TimeSpan elevated &&
            now - elevated >= parameters.PressureSustain)
        {
            EpisodeActive = true;
            LastExit = PolicyReason.None;
            return PolicyReason.PressureEpisodeStarted;
        }
        if (EpisodeActive && _level == PhysicalPressureLevel.Normal && _normalSince is TimeSpan normal &&
            now - normal >= parameters.RecoveryHysteresis)
        {
            EpisodeActive = false;
            LastExit = PolicyReason.PressureRecovered;
            return PolicyReason.PressureEpisodeEnded;
        }
        if (EpisodeActive && _unknownSince is TimeSpan unknown && now - unknown >= parameters.UnknownPressureGrace)
        {
            EpisodeActive = false;
            LastExit = PolicyReason.UnknownPressureGraceExpired;
            return PolicyReason.PressureEpisodeEnded;
        }
        return PolicyReason.None;
    }

    public PressureView View(TimeSpan now) => new(_level, Known, EpisodeActive,
        _level == PhysicalPressureLevel.Elevated ? now - _elevatedSince : null,
        _level == PhysicalPressureLevel.Normal ? now - _normalSince : null,
        _unknownSince is TimeSpan unknown ? now - unknown : null,
        CommitWarning);

    private void Expire(TimeSpan now)
    {
        if (_level != PhysicalPressureLevel.Unknown && _lastKnownAt is TimeSpan last && now - last > parameters.ObservationMaxAge)
            MarkUnknown(last + parameters.ObservationMaxAge);
    }

    private void MarkUnknown(TimeSpan since)
    {
        _elevatedSince = null;
        _normalSince = null;
        _unknownSince ??= since;
        _level = PhysicalPressureLevel.Unknown;
    }
}
