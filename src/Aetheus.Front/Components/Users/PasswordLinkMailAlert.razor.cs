// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Users;

/// <summary>The outcome of a set-password mail (R-14), in the colour of what happened.</summary>
public partial class PasswordLinkMailAlert
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public WelcomeMailResultDto Result { get; set; } = default!;

    private LyraSeverity Severity => Result.Status switch
    {
        WelcomeMailStatus.Sent => LyraSeverity.Success,
        WelcomeMailStatus.NotConfigured => LyraSeverity.Warning,
        _ => LyraSeverity.Danger
    };

    private string CssClass => "password-link-mail password-link-mail-" + Result.Status.ToString().ToLowerInvariant();

    private string Text => string.Format(L[MessageKey(Result)].Value, Result.To);

    /// <summary>The resource key of the sentence telling what became of the mail, its one argument the address.</summary>
    internal static string MessageKey(WelcomeMailResultDto result) => result.Status switch
    {
        WelcomeMailStatus.Sent => "PasswordLinkMailSent",
        WelcomeMailStatus.NotConfigured => result.Reason == WelcomeMailReason.NoPublicAddress
            ? "PasswordLinkMailNoPublicAddress"
            : "PasswordLinkMailNoSender",
        _ => "PasswordLinkMailFailed"
    };

    /// <summary>R-64: a mail that did not leave never fails what triggered it; the person who triggered it is told so
    /// by a warning toast, on top of the alert the page keeps.</summary>
    internal static void NotifyNotSent(NotifyHelper toast, WelcomeMailResultDto result) =>
        toast.Warning("MailNotSent", MessageKey(result), result.To ?? string.Empty);
}
