// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Blazor.Components;

namespace Aetheus.Front.Components.Shared;

/// <summary>Route toasts through the shared LE host and use the summary as the message when detail
/// is absent because LE requires a nonempty message; report errors with a correlation identifier so
/// administrators can locate their system-log context.</summary>
public class NotifyHelper(
    LyraOverlayService overlay,
    IStringLocalizer<AppStrings> localizer,
    ClientErrorReporter? reporter = null,
    AuthStateProvider? auth = null)
{
    internal static readonly TimeSpan InfoDuration = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan WarningDuration = TimeSpan.FromSeconds(7);
    internal static readonly TimeSpan ErrorDuration = TimeSpan.FromSeconds(10);

    public void Success(string titleKey, string messageKey, params object[] args) =>
        Raise(LyraSeverity.Success, localizer[titleKey].Value, FormatMessage(messageKey, args));

    /// <summary>A toast with one button (for example "Undo"). The message is already a sentence, the action
    /// key a resource key. It stays as long as a warning so the reader has time to reach the button.</summary>
    public void Notify(LyraSeverity severity, string titleKey, string rawMessage, string actionKey, Func<Task> action) =>
        overlay.Notify(
            string.IsNullOrWhiteSpace(rawMessage) ? localizer[titleKey].Value : rawMessage,
            severity,
            string.IsNullOrWhiteSpace(rawMessage) ? null : localizer[titleKey].Value,
            WarningDuration,
            localizer[actionKey].Value,
            action);

    public void Error(string titleKey, string messageKey, params object[] args) =>
        ErrorRaw(localizer[titleKey].Value, FormatMessage(messageKey, args));

    /// <summary>
    /// A save that did not go through. A refusal the server explains (a 4xx with its reason, such as "an
    /// organization keeps at least one Owner") is a business answer: the reader gets that reason under a
    /// "save refused" title, as a warning that is not reported as a client error (O-18: ten such refusals reached
    /// the system log as client errors on 2026-12-05 while the page only said "save failed"). Any other failure
    /// keeps the error toast and its report.
    /// </summary>
    public void SaveFailed<TValue, TError>(ApiOutcome<TValue, TError> outcome)
        where TValue : class
        where TError : class
    {
        if (outcome.StatusCode is { } status && (int)status is >= 400 and < 500
            && outcome.LocalizedErrorMessage(localizer) is { Length: > 0 } reason)
        {
            Raise(LyraSeverity.Warning, localizer["SaveRefused"].Value, reason);
            return;
        }
        Error("Error", "SaveFailed");
    }

    /// <summary>
    /// O-21: a mutation that did not go through, sent with <c>SendForRefusalAsync</c> (the global notifier stays out).
    /// Any 4xx is the server refusing a business rule or a right (the last Owner, one's own account, an access the
    /// caller lacks): the reader gets its reason, or the status's plain sentence when the server gave none, as a
    /// warning that is not reported as a client error. Anything else is a failure: the error toast
    /// (<paramref name="failedKey"/>) and its report.
    /// </summary>
    public void Refused<TValue, TError>(ApiOutcome<TValue, TError> outcome, string failedKey = "SaveFailed")
        where TValue : class
        where TError : class
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (outcome.StatusCode is { } status && (int)status is >= 400 and < 500 && status != System.Net.HttpStatusCode.Unauthorized)
        {
            var reason = outcome.LocalizedErrorMessage(localizer) is { Length: > 0 } stated
                ? stated
                : localizer[status switch
                {
                    System.Net.HttpStatusCode.Forbidden => "AccessDenied",
                    System.Net.HttpStatusCode.NotFound => "ResourceNotFound",
                    System.Net.HttpStatusCode.Conflict => "ConflictingOperation",
                    _ => "InvalidRequest"
                }].Value;
            Raise(LyraSeverity.Warning, localizer["SaveRefused"].Value, reason);
            return;
        }
        Error("Error", failedKey);
    }

    public void Info(string titleKey, string messageKey, params object[] args) =>
        Raise(LyraSeverity.Info, localizer[titleKey].Value, FormatMessage(messageKey, args));

    internal static readonly TimeSpan PendingDuration = TimeSpan.FromSeconds(60);

    /// <summary>An info notice for work still in flight: it stays (up to a minute) until the caller removes it
    /// with <see cref="Dismiss"/>, instead of vanishing after the usual five seconds while the work goes on.</summary>
    public Guid Pending(string titleKey, string messageKey) =>
        overlay.Notify(localizer[messageKey].Value, LyraSeverity.Info, localizer[titleKey].Value, PendingDuration);

    public void Dismiss(Guid id) => overlay.Dismiss(id);

    public void Warning(string titleKey, string messageKey, params object[] args) =>
        Raise(LyraSeverity.Warning, localizer[titleKey].Value, FormatMessage(messageKey, args));

    public void Notify(LyraSeverity severity, string titleKey, string rawMessage)
    {
        if (severity == LyraSeverity.Danger)
        {
            ErrorRaw(localizer[titleKey].Value, rawMessage);
            return;
        }
        Raise(severity, localizer[titleKey].Value, rawMessage);
    }

    private string FormatMessage(string messageKey, object[] args) =>
        args.Length > 0
            ? string.Format(localizer[messageKey].Value, args)
            : localizer[messageKey].Value;

    public void Success(string summaryKey) =>
        Raise(LyraSeverity.Success, localizer[summaryKey].Value, string.Empty);

    public void Error(string summaryKey) =>
        ErrorRaw(localizer[summaryKey].Value, string.Empty);

    public void ErrorRaw(
        string summary,
        string detail,
        string? correlationId = null,
        bool reportClientError = true)
    {
        correlationId ??= Guid.NewGuid().ToString("N");
        if (reportClientError)
            reporter?.Report(
                correlationId,
                summary,
                string.IsNullOrWhiteSpace(detail) ? summary : detail);

        // Relative to <base href="/">, without the leading slash: LE checks the link with
        // Uri.TryCreate(RelativeOrAbsolute), which on Linux (where the tests also run) reads "/admin/…"
        // as an absolute file URI and refuses it.
        var logsHref = auth?.IsAdmin == true
            ? $"admin/system-logs?search={Uri.EscapeDataString(correlationId)}"
            : null;
        Raise(LyraSeverity.Danger, summary, detail, logsHref);
    }

    private void Raise(LyraSeverity severity, string summary, string detail, string? detailsHref = null)
    {
        var hasDetail = !string.IsNullOrWhiteSpace(detail);
        overlay.Notify(
            hasDetail ? detail : summary,
            severity,
            hasDetail ? summary : null,
            DurationOf(severity),
            detailsHref);
    }

    internal static TimeSpan DurationOf(LyraSeverity severity) => severity switch
    {
        LyraSeverity.Danger => ErrorDuration,
        LyraSeverity.Warning => WarningDuration,
        _ => InfoDuration
    };

}
