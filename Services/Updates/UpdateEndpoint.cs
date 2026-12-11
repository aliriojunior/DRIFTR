using PokeQuad.Config;

namespace PokeQuad.Services.Updates;

/// <summary>Which URLs the updater may contact. Production: HTTPS to GitHub and its release-asset hosts only.</summary>
public sealed class UpdateTransportPolicy
{
    private readonly HashSet<string> _hosts;
    private readonly int? _loopbackHttpPort;

    private UpdateTransportPolicy(IEnumerable<string> hosts, int? loopbackHttpPort)
    {
        _hosts = new HashSet<string>(hosts, StringComparer.OrdinalIgnoreCase);
        _loopbackHttpPort = loopbackHttpPort;
    }

    /// <summary>github.com serves the release download URL, which redirects to one of GitHub's asset hosts.</summary>
    public static UpdateTransportPolicy GitHub { get; } =
        new(["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"], null);

    /// <summary>Tests and the isolated end-to-end harness only: plain HTTP to 127.0.0.1 on one port.</summary>
    internal static UpdateTransportPolicy LoopbackForTests(int port) => new(["127.0.0.1"], port);

    public bool IsAllowed(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        if (_loopbackHttpPort is int port)
            return uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" && uri.Port == port;
        return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.HostNameType == UriHostNameType.Dns &&
               _hosts.Contains(uri.IdnHost);
    }
}

/// <summary>The release feed, the only accepted download location and the transport policy, resolved once.</summary>
public sealed class UpdateEndpoint
{
    private UpdateEndpoint(Uri releasesApi, Uri downloadBase, UpdateTransportPolicy policy)
    {
        ReleasesApi = releasesApi;
        DownloadBase = downloadBase;
        Policy = policy;
    }

    public Uri ReleasesApi { get; }
    public Uri DownloadBase { get; }
    public UpdateTransportPolicy Policy { get; }
    public static string Repository => $"{AppConfig.UpdateOwner}/{AppConfig.UpdateRepository}";

    public static UpdateEndpoint Production { get; } = new(AppConfig.UpdateReleasesApiUri,
        new Uri($"https://github.com/{AppConfig.UpdateOwner}/{AppConfig.UpdateRepository}/releases/download/"), UpdateTransportPolicy.GitHub);

    public static UpdateEndpoint Current { get; } = Resolve();

    /// <summary>A release asset is accepted only at exactly <c>…/releases/download/{tag}/{name}</c> of the official repository.</summary>
    public Uri ExpectedAssetUri(string tag, string name) =>
        new(DownloadBase, $"{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(name)}");

    internal static UpdateEndpoint ForLoopbackTests(int port) => new(
        new Uri($"http://127.0.0.1:{port}/repos/{Repository}/releases?per_page=30"),
        new Uri($"http://127.0.0.1:{port}/download/"), UpdateTransportPolicy.LoopbackForTests(port));

    private static UpdateEndpoint Resolve()
    {
#if DRIFTR_UPDATER_E2E
        // The updater end-to-end harness build only (tools/updater-e2e): a loopback feed. Every other build, including
        // the public release and the owner preview, compiles without this branch.
        string? feed = Environment.GetEnvironmentVariable("DRIFTR_UPDATE_TEST_FEED_PORT");
        if (int.TryParse(feed, out int port) && port is > 1024 and < 65536) return ForLoopbackTests(port);
#endif
        return Production;
    }
}
