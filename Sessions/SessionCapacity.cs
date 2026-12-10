using PokeQuad.Services;
using PokeQuad.Models;

namespace PokeQuad.Sessions;

/// <summary>
/// How many browser sessions may run at once. Production capacity always comes from the licence entitlement
/// (FREE 1, PRO 4, and authenticated ULTRA 16). A synthetic capacity exists only
/// for isolated diagnostics and scalability experiments; no production code path creates one.
/// </summary>
public sealed record SessionCapacity
{
    public const int SyntheticMaximum = 64;

    private SessionCapacity(int maxSessions, bool isSynthetic)
    {
        MaxSessions = maxSessions;
        IsSynthetic = isSynthetic;
    }

    public int MaxSessions { get; }

    /// <summary>True only for diagnostics harnesses. Customer-facing code must never show or rely on it.</summary>
    public bool IsSynthetic { get; }

    /// <summary>Legacy numeric entitlement. A count alone cannot authorize ULTRA.</summary>
    public static SessionCapacity FromEntitlement(int serverMaxSessions) =>
        new(EntitlementPolicy.NormalizeMaxSessions(serverMaxSessions), isSynthetic: false);

    public static SessionCapacity FromAuthenticatedLicense(LicenseValidationResponse license, bool officialEndpoint) =>
        new(EntitlementPolicy.AuthenticatedMaxSessions(license, officialEndpoint, DateTimeOffset.UtcNow), isSynthetic: false);

    /// <summary>For local scalability experiments only (for example 16 synthetic sessions).</summary>
    public static SessionCapacity SyntheticForDiagnostics(int maxSessions) =>
        maxSessions is >= 1 and <= SyntheticMaximum
            ? new SessionCapacity(maxSessions, isSynthetic: true)
            : throw new ArgumentOutOfRangeException(nameof(maxSessions));

    /// <summary>
    /// The FREE rule from 1.x: a FREE entitlement may use only legacy Account 1. Synthetic capacities allow
    /// every legacy slot. Non-legacy profiles are limited by the session count alone.
    /// </summary>
    public bool AllowsLegacySlot(int slot) =>
        IsSynthetic ? slot is >= 1 and <= ProfileRegistry.LegacySlotCount : EntitlementPolicy.CanUseAccount(slot, MaxSessions);
}
