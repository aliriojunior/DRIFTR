using System.Windows.Threading;

namespace PokeQuad.Sessions;

/// <summary>Session state is UI-thread affine (WebView2 controls are). Injected so tests can model both sides.</summary>
public interface IUiThreadAccess
{
    bool CheckAccess();
}

public sealed class DispatcherUiThreadAccess(Dispatcher dispatcher) : IUiThreadAccess
{
    public bool CheckAccess() => dispatcher.CheckAccess();
}

internal static class UiThreadAccessExtensions
{
    public static void VerifyAccess(this IUiThreadAccess access)
    {
        if (!access.CheckAccess())
            throw new InvalidOperationException("Browser sessions may only be changed on the UI thread.");
    }
}
