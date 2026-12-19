// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.WebAnalytics;

/// <summary>The fixed sentences of the general privacy notice. Every member is required, so a language
/// that misses one does not compile. Values (names, numbers, dates) are never part of a sentence: the
/// page shows them beside a label.</summary>
internal sealed record PrivacyNoticeText
{
    public required string Title { get; init; }
    public required string Intro { get; init; }
    public required string ControllerHeading { get; init; }
    public required string ProcessingHeading { get; init; }
    public required string DataLabel { get; init; }
    public required string AccessLogsTitle { get; init; }
    public required string AccessLogsData { get; init; }
    public required string AccessLogsPurpose { get; init; }
    public required string RetentionDaysLabel { get; init; }
    public required string AudienceData { get; init; }
    public required string AudienceAnonymousRecognition { get; init; }
    public required string AudienceSignedInRecognition { get; init; }
    public required string AudienceObjection { get; init; }
    public required string AudienceDoNotTrack { get; init; }
    public required string AudienceDetailsLink { get; init; }
    public required string DetailedRetentionLabel { get; init; }
    public required string SessionRetentionLabel { get; init; }
    public required string AggregateRetentionLabel { get; init; }
    public required string TelemetryPurpose { get; init; }
    public required string RecipientsHeading { get; init; }
    public required string RecipientsIntro { get; init; }
    public required string HostingProviderLabel { get; init; }
    public required string CountryLabel { get; init; }
    public required string DataInEea { get; init; }
    public required string Transfer { get; init; }
    public required string CookiesHeading { get; init; }
    public required string CookiesIntro { get; init; }
    public required string CookieNameLabel { get; init; }
    public required string CookieLifetimeLabel { get; init; }
    public required string CookieSession { get; init; }
    public required string OptOutCookiePurpose { get; init; }
    public required string AntiforgeryCookiePurpose { get; init; }
    public required string NoCookies { get; init; }
    public required string RightsHeading { get; init; }
    public required string Rights { get; init; }
    public required string RightsHow { get; init; }
    public required string Complaint { get; init; }
    public required string OtherHeading { get; init; }
    public required string NoSale { get; init; }
    public required string NoAutomatedDecision { get; init; }
    public required string LastUpdated { get; init; }
}

/// <summary>The privacy notice in the 24 official EU languages, selected like the
/// audience-measurement page (<see cref="PrivacyTranslations.CurrentLanguage"/>, English fallback).
/// French and English are the reference texts; Maltese is machine-written and needs a review by a
/// native speaker, like the other tables of the package.</summary>
internal static class PrivacyNoticeTranslations
{
    private static readonly IReadOnlyDictionary<string, PrivacyNoticeText> Texts =
        new[]
            {
                PrivacyNoticeTextsWestern.Texts,
                PrivacyNoticeTextsSouthern.Texts,
                PrivacyNoticeTextsCentral.Texts,
                PrivacyNoticeTextsNorthern.Texts
            }
            .SelectMany(group => group)
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);

    public static PrivacyNoticeText Current => Texts[PrivacyTranslations.CurrentLanguage];

    internal static IEnumerable<string> SupportedLanguages => Texts.Keys;
}
