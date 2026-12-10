using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace PokeQuad.Sessions;

/// <summary>
/// A WebView2 control owned by one orchestrated session. It is created on attach, placed in the given WPF
/// panel, shown or hidden through WPF visibility (WebView2 follows it), and disposed on close. It never
/// injects script and never touches the profile's data.
/// </summary>
public sealed class WebView2SessionHost : ISessionBrowserHost<CoreWebView2Environment>
{
    private readonly Panel _container;
    private readonly Uri _startUri;
    private WebView2? _control;
    private CoreWebView2? _core;
    private bool _faulted;

    public WebView2SessionHost(Panel container, Uri startUri)
    {
        _container = container;
        _startUri = startUri;
    }

    public WebView2? Control => _control;
    public event EventHandler<BrowserHostEvent>? HostEvent;

    public async Task AttachAsync(EnvironmentLease<CoreWebView2Environment> lease)
    {
        _control = new WebView2 { Visibility = Visibility.Collapsed };
        _container.Children.Add(_control);
        await WebView2SessionBinding.EnsureAsync(_control, lease);
        _core = _control.CoreWebView2;
        _core.ProcessFailed += OnProcessFailed;
        _core.NavigationCompleted += OnNavigationCompleted;
        _core.Navigate(_startUri.AbsoluteUri);
    }

    public void SetVisible(bool visible)
    {
        if (_control is not null) _control.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public void CleanupAfterFailedAttach() => Close();

    public void Close()
    {
        if (_core is not null)
        {
            try
            {
                _core.ProcessFailed -= OnProcessFailed;
                _core.NavigationCompleted -= OnNavigationCompleted;
            }
            catch (Exception)
            {
                // A crashed browser may already have released its event source.
            }
            _core = null;
        }
        if (_control is not null)
        {
            _container.Children.Remove(_control);
            _control.Dispose();
            _control = null;
        }
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (e.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited) return;
        _faulted = true;
        HostEvent?.Invoke(this, BrowserHostEvent.BrowserProcessExited);
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess || !_faulted) return;
        _faulted = false;
        HostEvent?.Invoke(this, BrowserHostEvent.Recovered);
    }
}

public sealed class WebView2SessionHostFactory(Panel container, Func<SavedProfile, Uri> startUri)
    : ISessionBrowserHostFactory<CoreWebView2Environment>
{
    public ISessionBrowserHost<CoreWebView2Environment> Create(SavedProfile profile) =>
        new WebView2SessionHost(container, startUri(profile));
}

/// <summary>Observes <see cref="CoreWebView2Environment.BrowserProcessExited"/> for the orchestrator's stop order.</summary>
public sealed class WebView2BrowserExitObserver : IBrowserExitObserver<CoreWebView2Environment>
{
    public Task WhenExitedAsync(CoreWebView2Environment environment)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CoreWebView2BrowserProcessExitedEventArgs>? handler = null;
        handler = (_, _) =>
        {
            environment.BrowserProcessExited -= handler;
            exited.TrySetResult();
        };
        environment.BrowserProcessExited += handler;
        return exited.Task;
    }
}
