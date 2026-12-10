using System.IO;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace PokeQuad.Sessions;

/// <summary>Creates CoreWebView2Environments exactly as DRIFTR 1.x does (folder only, default options).</summary>
public sealed class WebView2EnvironmentFactory : IBrowserEnvironmentFactory<CoreWebView2Environment>
{
    public async Task<CoreWebView2Environment> CreateAsync(string userDataFolder)
    {
        Directory.CreateDirectory(userDataFolder);
        return await CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder);
    }
}

public static class WebView2SessionBinding
{
    /// <summary>
    /// Attaches a WPF WebView2 to a leased environment. Legacy storage uses the folder's default profile
    /// (identical to DRIFTR 1.x); shared storage selects its named profile through controller options.
    /// </summary>
    /// <remarks>
    /// A runtime-probe process must have activated <see cref="Services.TestIsolationGuard"/>: the guard is attached
    /// here, before any navigation, and a probe without it fails closed. The product never activates it.
    /// </remarks>
    public static async Task EnsureAsync(WebView2 control, EnvironmentLease<CoreWebView2Environment> lease)
    {
        Services.TestIsolationGuard.RequireForProbeProcess();
        if (lease.Storage.ProfileName is null)
        {
            await control.EnsureCoreWebView2Async(lease.Environment);
        }
        else
        {
            CoreWebView2ControllerOptions options = lease.Environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = lease.Storage.ProfileName;
            options.IsInPrivateModeEnabled = false;
            await control.EnsureCoreWebView2Async(lease.Environment, options);
        }
        Services.TestIsolationGuard.Attach(control.CoreWebView2);
    }
}
