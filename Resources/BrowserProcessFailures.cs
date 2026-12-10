using System.Collections.Immutable;
using Microsoft.Web.WebView2.Core;

namespace PokeQuad.Resources;

public enum BrowserFailureCategory { Browser, Renderer, FrameRenderer, Gpu, Utility, Other }
public enum BrowserFailureImpact { BrowserUnavailable, PageUnavailable, PageUnresponsive, Diagnostic }

/// <summary>
/// One process incident. <see cref="Sequence"/> is unique and increasing within the application run, so an interface
/// can tell incidents apart and know which are new. <see cref="SessionId"/> and <see cref="EnvironmentId"/> name the
/// generation it happened to: compare them with the current account rows to separate current from historical incidents
/// (<see cref="AttributedResourceSnapshot.IsCurrent"/>).
/// </summary>
public sealed record BrowserProcessFailure(
    DateTimeOffset At, string ProfileId, Guid SessionId, Guid EnvironmentId,
    CoreWebView2ProcessFailedKind Kind,
    BrowserFailureCategory Category, BrowserFailureImpact Impact, long Sequence = 0, DateTimeOffset? RecoveredAt = null);

/// <summary>Dispatcher-owned, finite diagnostic records. No event arguments or browser references escape.</summary>
public sealed class BrowserProcessFailureJournal
{
    public const int Capacity = 32;
    private readonly List<BrowserProcessFailure> _recent = new(Capacity);
    private long _sequence;

    /// <summary>Incidents recorded since start, including those no longer retained.</summary>
    public long TotalRecorded => _sequence;

    public ImmutableArray<BrowserProcessFailure> Snapshot() => [.. _recent];

    public void Record(DateTimeOffset at, string profileId, Guid sessionId, Guid environmentId,
        CoreWebView2ProcessFailedKind kind)
    {
        (BrowserFailureCategory category, BrowserFailureImpact impact) = Classify(kind);
        if (_recent.Count == Capacity) _recent.RemoveAt(0);
        _recent.Add(new(at, profileId, sessionId, environmentId, kind, category, impact, ++_sequence));
    }

    // Only the same browser generation can confirm recovery from a main renderer incident.
    public void RecordRendererRecovery(DateTimeOffset at, Guid sessionId, Guid environmentId)
    {
        for (int i = 0; i < _recent.Count; i++)
        {
            BrowserProcessFailure failure = _recent[i];
            if (failure.SessionId == sessionId && failure.EnvironmentId == environmentId &&
                failure.At <= at && failure.RecoveredAt is null &&
                failure.Impact is BrowserFailureImpact.PageUnavailable or BrowserFailureImpact.PageUnresponsive)
                _recent[i] = failure with { RecoveredAt = at };
        }
    }

    public static (BrowserFailureCategory Category, BrowserFailureImpact Impact) Classify(CoreWebView2ProcessFailedKind kind) =>
        kind switch
        {
            CoreWebView2ProcessFailedKind.BrowserProcessExited => (BrowserFailureCategory.Browser, BrowserFailureImpact.BrowserUnavailable),
            CoreWebView2ProcessFailedKind.RenderProcessExited => (BrowserFailureCategory.Renderer, BrowserFailureImpact.PageUnavailable),
            CoreWebView2ProcessFailedKind.RenderProcessUnresponsive => (BrowserFailureCategory.Renderer, BrowserFailureImpact.PageUnresponsive),
            CoreWebView2ProcessFailedKind.FrameRenderProcessExited => (BrowserFailureCategory.FrameRenderer, BrowserFailureImpact.Diagnostic),
            CoreWebView2ProcessFailedKind.GpuProcessExited => (BrowserFailureCategory.Gpu, BrowserFailureImpact.Diagnostic),
            CoreWebView2ProcessFailedKind.UtilityProcessExited => (BrowserFailureCategory.Utility, BrowserFailureImpact.Diagnostic),
            CoreWebView2ProcessFailedKind.SandboxHelperProcessExited or CoreWebView2ProcessFailedKind.PpapiPluginProcessExited
                or CoreWebView2ProcessFailedKind.PpapiBrokerProcessExited or CoreWebView2ProcessFailedKind.UnknownProcessExited
                => (BrowserFailureCategory.Other, BrowserFailureImpact.Diagnostic),
            _ => (BrowserFailureCategory.Other, BrowserFailureImpact.Diagnostic)
        };
}
