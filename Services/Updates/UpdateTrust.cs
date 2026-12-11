namespace PokeQuad.Services.Updates;

/// <summary>
/// Public keys (ECDSA P-256, SubjectPublicKeyInfo) that may sign DRIFTR update manifests. Only public keys are in the
/// source; the private halves exist solely in the owner's offline, DPAPI-protected signing store and in encrypted
/// offline backups (docs/updater-signing.md). Key "a" signs releases; key "b" is a recovery key kept offline, so the
/// loss or retirement of "a" never strands installed copies. Retiring a key means shipping a release (signed with a
/// key that stays trusted) whose list no longer contains it.
/// </summary>
public static class UpdateTrust
{
    private static readonly (string Id, string PublicKey)[] ReleaseKeys =
    [
        ("driftr-update-2026-a", "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEMp0f/yf8ArRwziHSl3KtRcW2ZmPHh6uOXnAAoo193zf9tWhTrNAthnAx/cuT8FVm0FJuTGOwLOe9M4BELgQ5qQ=="),
        ("driftr-update-2026-b", "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEJaCRVLRHxieCBfKwI7KsNB/6ZcKtGOmbDIrtW7gIf58/K+jz8D+IP9v9GBHi45y0PW7M//xWJ9IjaVfDgmmPMg=="),
    ];

    public static IReadOnlyDictionary<string, byte[]> ReleaseKeySet { get; } =
        ReleaseKeys.ToDictionary(item => item.Id, item => Convert.FromBase64String(item.PublicKey), StringComparer.Ordinal);

    /// <summary>The keys this build trusts.</summary>
    public static IReadOnlyDictionary<string, byte[]> Current { get; } = Resolve();

    private static IReadOnlyDictionary<string, byte[]> Resolve()
    {
#if DRIFTR_UPDATER_E2E
        // The updater end-to-end harness build only: it signs with a throwaway key ("id=base64"), which replaces the
        // release keys, so that build never accepts a real release manifest and no other build reads this variable.
        string? testKey = Environment.GetEnvironmentVariable("DRIFTR_UPDATE_TEST_PUBLIC_KEY");
        if (!string.IsNullOrWhiteSpace(testKey) && testKey.IndexOf('=') is int split and > 0)
            return new Dictionary<string, byte[]>(StringComparer.Ordinal) { [testKey[..split]] = Convert.FromBase64String(testKey[(split + 1)..]) };
#endif
        return ReleaseKeySet;
    }
}
