namespace PokeQuad.Models;

/// <summary>A GitHub release asset as listed by the releases API (unverified until the signed manifest confirms it).</summary>
public sealed record ReleaseAsset(string Name, long Size, Uri DownloadUrl, string State);

public sealed record PublishedRelease(string TagName, bool IsDraft, bool IsPrerelease, Uri HtmlUrl,
    IReadOnlyList<ReleaseAsset>? Assets = null);

public sealed record AvailableUpdate(SemanticVersion Version, Uri ReleasePage, string TagName = "",
    IReadOnlyList<ReleaseAsset>? Assets = null);

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, SemanticVersion CurrentVersion,
    AvailableUpdate? Update = null);
