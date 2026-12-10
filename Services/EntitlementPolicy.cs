using PokeQuad.Models;

namespace PokeQuad.Services;

public static class EntitlementPolicy
{
    // ULTRA requires the exact device-authorized plan and count from the official licensing API.
    public static int AuthenticatedMaxSessions(LicenseValidationResponse license, bool officialEndpoint, DateTimeOffset now)
    {
        if (!license.Valid || !license.DeviceAuthorized || license.MaxDevices != 1 ||
            !string.Equals(license.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase))
            return 1;
        return (license.Plan?.ToUpperInvariant(), license.MaxSessions) switch
        {
            ("PRO" or "PRO_MONTHLY" or "PRO_ANNUAL" or "PRO_LIFETIME", 4) when
                license.ExpiresAt is null || license.ExpiresAt > now => 4,
            ("ULTRA_MONTHLY", 16) when officialEndpoint && license.ExpiresAt > now => 16,
            ("ULTRA_LIFETIME", 16) when officialEndpoint && license.ExpiresAt is null => 16,
            _ => 1
        };
    }

    public static int NormalizeMaxSessions(int serverValue) => serverValue >= 4 ? 4 : 1;

    public static bool CanUseAccount(int accountNumber, int maxSessions) =>
        accountNumber >= 1 && accountNumber <= NormalizeMaxSessions(maxSessions);

    public static bool CanUseLayout(LayoutMode layout, int maxSessions) => layout switch
    {
        LayoutMode.Solo => true,
        LayoutMode.Duo => NormalizeMaxSessions(maxSessions) >= 2,
        LayoutMode.Three => NormalizeMaxSessions(maxSessions) >= 3,
        LayoutMode.Quad => NormalizeMaxSessions(maxSessions) >= 4,
        _ => false
    };

    public static LayoutMode EnforceLayout(LayoutMode preferred, int maxSessions) =>
        CanUseLayout(preferred, maxSessions) ? preferred : LayoutMode.Solo;
}
