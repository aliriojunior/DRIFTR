using PokeQuad.Library;
using PokeQuad.Resources;
using PokeQuad.Resources.Policy;
using PokeQuad.Sessions;

namespace PokeQuad.Presentation;

public enum MemoryBudgetStatus { Within, Approaching, Above, Optimizing, Unable, Unavailable, NoTarget, Inactive }

public sealed record ResourceControlsSummary(string Selected, string Effective, string Availability, string Ram,
    string Coverage, string Budget, string Utilization, string Status, string Pressure, string Sessions, string Actions,
    bool BudgetWarning, bool RestoreWarning);

public sealed class ResourceControlsModel : ResourceItemBase
{
    private readonly ResourcePolicyService? _policy;
    private readonly Func<ResourceControlPreferences, bool>? _save;
    private ResourceControlPreferences _preferences;
    private ResourceControlsSummary? _summary;
    private string? _errorKey;

    internal ResourceControlsModel(ResourcePolicyService? policy, ResourceControlPreferences? preferences,
        Func<ResourceControlPreferences, bool>? save)
    {
        _policy = policy;
        _preferences = preferences ?? policy?.Preferences ?? ResourceControlPreferences.Default;
        _save = save;
    }

    public ResourceControlPreferences Preferences => _preferences;
    public bool CanEdit => _save is not null;
    public bool OwnerPreview => Config.AppConfig.IsOwnerPreview;
    public bool CanOwnerOptIn =>
#if DRIFTR_OWNER_PREVIEW
        _policy?.OwnerPreviewAuthorized == true && CanDisable;
#else
        false;
#endif

    public bool OwnerConsented =>
#if DRIFTR_OWNER_PREVIEW
        _policy?.OwnerPreviewConsent == true;
#else
        false;
#endif

    internal void SetOwnerPreviewConsent(bool enabled)
    {
#if DRIFTR_OWNER_PREVIEW
        _policy?.SetOwnerPreviewConsent(enabled);
#endif
        Raise(nameof(OwnerConsented));
        Raise(nameof(CanOwnerOptIn));
    }
    public bool CanDisable => CanEdit && !Preferences.Disabled && _policy?.IsEmergencyLatched != true;
    public ResourceControlsSummary? Summary { get => _summary; private set => Set(ref _summary, value); }
    public string Error => _errorKey is null ? string.Empty : UiText.Instance[_errorKey];

    internal bool Save(ResourceControlPreferences value)
    {
        if (_save is null || !value.IsValid) return false;
        bool saved = _save(value);
        if (saved || value.Disabled) _preferences = value;
        ErrorKey(saved ? null : "controls.save.error");
        Raise(nameof(Preferences));
        Raise(nameof(CanDisable));
        return saved;
    }

    /// <summary>Adopts preferences saved elsewhere (Settings). Only valid values are taken.</summary>
    internal void Reload(ResourceControlPreferences value)
    {
        if (!value.IsValid) return;
        _preferences = value;
        ErrorKey(null);
        Raise(nameof(Preferences));
        Raise(nameof(CanDisable));
    }

    internal void ErrorKeyForLanguageChange() => Raise(nameof(Error));

    internal void ErrorKey(string? key)
    {
        _errorKey = key;
        Raise(nameof(Error));
    }

    internal void Render(AttributedResourceSnapshot? sample, DateTimeOffset now)
    {
        UiText text = UiText.Instance;
        PolicyEngineView? actual = _policy?.ActualView;
        bool disabled = Preferences.Disabled || _policy?.IsEmergencyLatched == true;
        bool active = actual is { Disabled: false, LockedOut: false, ApiUnsupported: false, ShutDown: false } && !disabled;
        string effective = disabled ? "controls.disabled" : actual is { LockedOut: true } ? "controls.locked"
            : actual is { ApiUnsupported: true } ? "controls.unsupported"
            : active ? $"controls.{actual!.Mode}" : "controls.inactive";
        string? availability = _policy?.IsEmergencyLatched == true ? "controls.reopen" : OwnerPreview ? OwnerPreviewAvailability() : null;
        TimeSpan maxAge = _policy?.Parameters.ObservationMaxAge ?? ResourcePolicyParameters.Default.ObservationMaxAge;
        long? ram = PolicyObservations.MeasuredApplicationRam(sample, now, maxAge);
        long? target = Preferences.BudgetBytes;
        int optimized = actual?.Sessions.Count(item => item.ConfirmedBy == TargetConfirmation.Applied && item.Confirmed == MemoryTarget.Low) ?? 0;
        int pending = actual?.Sessions.Count(item => item.Pending is not null) ?? 0;
        int unresolved = actual?.Sessions.Count(item => item.RestoreUnresolved) ?? 0;
        bool canOptimizeMore = actual?.Sessions.Any(item => item.State == SessionState.Running &&
            item.Presence == SessionPresence.Background && !item.PoppedOut && !item.RestoreUnresolved &&
            !item.LowDisabled && item.Confirmed != MemoryTarget.Low) == true;
        MemoryBudgetStatus status = StatusFor(ram, target, active, actual?.Mode, canOptimizeMore, optimized, pending);
        TimeSpan? age = now - sample?.MeasuredAt;
        string coverage = sample is null ? text["controls.waiting"]
            : age > maxAge || age < -ResourcePolicyParameters.FutureTolerance ? text["controls.stale"]
            : text.Format("controls.fresh", Math.Max(0, age!.Value.TotalSeconds));
        if (sample is not null && ram is null && age <= maxAge && age >= -ResourcePolicyParameters.FutureTolerance)
            coverage += " · " + text["controls.partial"];
        if (sample is not null)
        {
            ResourceMetric<long> metric = sample.Application.PrivateWorkingSet;
            coverage = text.Format("controls.coverage", metric.Measured, metric.Observed, coverage);
        }
        string budget = Preferences.CustomGiB is decimal custom ? FormatGiB(custom, text) : text[$"controls.{Preferences.Budget}"];
        (int running, int visible, int background) = _policy?.SessionCounts() ??
            (sample?.Sessions.Running ?? 0, sample?.Sessions.Visible ?? 0, sample?.Sessions.Background ?? 0);
        PhysicalPressureLevel pressure = _policy?.PhysicalPressure ?? PhysicalPressureLevel.Unknown;
        string availabilityText = availability is null ? StatusText(_policy, actual, text) : text[availability];
#if DRIFTR_OWNER_PREVIEW
        if (_policy?.OwnerPreviewInactivity is { } loss)
            availabilityText += " " + text.Format("controls.owner.lastInactive",
                text[$"controls.owner.inactive.{loss.Reason}"], ResourceSummary.IncidentTime(loss.At, text.Culture));
#endif
        Summary = new(
            text.Format("controls.selected", text[$"controls.{Preferences.Mode}"]),
            text.Format("controls.effective", text[effective]), availabilityText,
            ram.HasValue ? FormatGiB((decimal)ram.Value / ResourceControlPreferences.BytesPerGiB, text) : "—",
            coverage, budget, ram.HasValue && target.HasValue ? text.Format("controls.usage", 100m * ram.Value / target.Value, budget) : budget,
            text[$"controls.{status}"], text[$"controls.pressure.{pressure}"],
            text.Format("controls.sessions", running, visible, background), text.Format("controls.actions", optimized, pending, unresolved),
            status is MemoryBudgetStatus.Above or MemoryBudgetStatus.Unable, unresolved > 0);
        Raise(nameof(CanDisable));
        Raise(nameof(OwnerConsented));
        Raise(nameof(CanOwnerOptIn));
    }

    private string OwnerPreviewAvailability()
    {
#if DRIFTR_OWNER_PREVIEW
        if (_policy?.OwnerPreviewAuthorized == true)
            return OwnerConsented ? "controls.owner.active" : "controls.owner.ready";
#endif
        return "controls.owner.unavailable";
    }

    /// <summary>
    /// DRIFTR 2.1: what memory optimization is doing now, or the main reason it is not lowering anything. Shown in the
    /// Resource Manager and in Settings. Never a savings figure.
    /// </summary>
    internal static string StatusText(ResourcePolicyService? policy, PolicyEngineView? actual, UiText text)
    {
        string key = StatusKey(policy, actual, out int optimized);
        return key == "controls.reason.active" ? text.Format(optimized == 1 ? "controls.reason.active.one" : key, optimized) : text[key];
    }

    internal static string StatusKey(ResourcePolicyService? policy, PolicyEngineView? actual, out int optimized)
    {
        optimized = 0;
        if (policy is null || actual is null) return "controls.reason.unavailable";
        if (policy.Preferences.Disabled || policy.IsEmergencyLatched || actual.Disabled) return "controls.reason.emergency";
        if (actual.ShutDown) return "controls.reason.unavailable";
        if (actual.Mode == PolicyMode.Performance) return "controls.reason.performance";
        if (actual.ApiUnsupported) return "controls.reason.unsupported";
        if (actual.LockedOut) return "controls.reason.lockout";
        optimized = actual.Sessions.Count(item => item.ConfirmedBy == TargetConfirmation.Applied && item.Confirmed == MemoryTarget.Low);
        if (optimized > 0) return "controls.reason.active";
        SessionPolicyView[] background = actual.Sessions.Where(item => item.State == SessionState.Running &&
            item.Presence == SessionPresence.Background && !item.PoppedOut).ToArray();
        if (background.Length == 0)
            return actual.Sessions.Any(item => item.State == SessionState.Running) ? "controls.reason.allVisible" : "controls.reason.noSessions";
        PolicyReason[] reasons = background.Select(item => item.Reason).ToArray();
        foreach ((PolicyReason reason, string reasonKey) in ReasonPriority)
            if (reasons.Contains(reason)) return reasonKey;
        return "controls.reason.waiting";
    }

    // The first reason present among background sessions explains the state; failures first, then what the mode waits for.
    private static readonly (PolicyReason Reason, string Key)[] ReasonPriority =
    [
        (PolicyReason.RestoreUnresolved, "controls.reason.restore"),
        (PolicyReason.SessionFailureLimit, "controls.reason.sessionFailures"),
        (PolicyReason.PressureUnknown, "controls.reason.pressureUnknown"),
        (PolicyReason.IdentityUnverified, "controls.reason.identity"),
        (PolicyReason.CommitOnlyPressure, "controls.reason.commitOnly"),
        (PolicyReason.PressureNotSustained, "controls.reason.noPressure"),
        (PolicyReason.ModeRuleNoLongerHolds, "controls.reason.noPressure"),
        (PolicyReason.PressureRecovered, "controls.reason.noPressure"),
        (PolicyReason.BudgetRecovered, "controls.reason.noPressure"),
        (PolicyReason.DwellPending, "controls.reason.dwell"),
        (PolicyReason.Suspended, "controls.reason.suspended"),
    ];

    internal static MemoryBudgetStatus StatusFor(long? ram, long? target, bool active, PolicyMode? mode,
        bool canOptimizeMore, int optimized, int pending)
    {
        if (!target.HasValue) return active ? MemoryBudgetStatus.NoTarget : MemoryBudgetStatus.Inactive;
        if (!ram.HasValue) return MemoryBudgetStatus.Unavailable;
        if (ram <= target)
            return ram >= (decimal)target * ResourcePolicyParameters.BudgetRecoveryPercent / 100 ? MemoryBudgetStatus.Approaching : MemoryBudgetStatus.Within;
        if (!active) return MemoryBudgetStatus.Above;
        if (mode == PolicyMode.Performance || !canOptimizeMore) return MemoryBudgetStatus.Unable;
        return optimized > 0 || pending > 0 ? MemoryBudgetStatus.Optimizing : MemoryBudgetStatus.Above;
    }

    private static string FormatGiB(decimal amount, UiText text) => amount.ToString("0.##", text.Culture) + " GiB";
}
