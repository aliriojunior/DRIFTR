namespace PokeQuad.Sessions;

/// <summary>Only for synthetic probes. Installs a single HTTP origin allowlist before any page can navigate.</summary>
internal sealed class ProbeBrowserBoundary
{
    private readonly Uri _origin;
    public ProbeBrowserBoundary(string? configured)
    {
        if (!Uri.TryCreate(configured, UriKind.Absolute, out Uri? origin) ||
            origin.Scheme != Uri.UriSchemeHttp || origin.Host != "127.0.0.1" ||
            origin.IsDefaultPort || origin.UserInfo.Length != 0)
            throw new InvalidOperationException("A synthetic probe requires a local HTTP fixture on 127.0.0.1 with an explicit port.");
        _origin = origin;
    }

    internal bool Allows(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) && uri.Scheme == _origin.Scheme &&
        uri.Host == _origin.Host && uri.Port == _origin.Port && uri.UserInfo.Length == 0;

}
