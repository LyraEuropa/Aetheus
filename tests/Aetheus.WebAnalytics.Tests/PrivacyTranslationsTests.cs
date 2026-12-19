// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.WebAnalytics.Tests;

public sealed class PrivacyTranslationsTests
{
    // The 24 official languages of the European Union (ISO 639-1), nothing more and nothing less.
    private static readonly string[] OfficialEuLanguages =
    [
        "bg", "hr", "cs", "da", "nl", "en", "et", "fi", "fr", "de", "el", "hu",
        "ga", "it", "lv", "lt", "mt", "pl", "pt", "ro", "sk", "sl", "es", "sv"
    ];

    public static TheoryData<string> Languages() => new(OfficialEuLanguages);

    [Fact]
    public void SupportedLanguages_AreExactlyTheTwentyFourOfficialEuLanguages() =>
        Assert.Equal(
            OfficialEuLanguages.Order(StringComparer.Ordinal),
            PrivacyTranslations.SupportedLanguages.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Languages))]
    public void EveryOfficialLanguage_HasEveryString(string language)
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);

            Assert.Equal(language, PrivacyTranslations.CurrentLanguage);
            AssertAllFilled(PrivacyTranslations.Current);
            AssertAllFilled(PrivacyTranslations.CurrentLabels);
            AssertAllFilled(PrivacyTranslations.CurrentTelemetry);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void FixedStatements_CoverExactlyTheTwentyFourOfficialEuLanguages() =>
        Assert.Equal(
            OfficialEuLanguages.Order(StringComparer.Ordinal),
            PrivacyFixedTranslations.SupportedLanguages.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Languages))]
    public void EveryOfficialLanguage_HasTheFixedPurposeLegalBasisAndTelemetryRetention(string language)
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);

            var fixedText = PrivacyFixedTranslations.Current;

            AssertAllFilled(fixedText);
            // The legal basis cites GDPR Article 6(1)(f), the retention states the package constant.
            Assert.Contains("6", fixedText.LegalBasis, StringComparison.Ordinal);
            Assert.Contains(
                AetheusWebAnalyticsDefaults.TelemetryRetentionMonths.ToString(CultureInfo.InvariantCulture),
                fixedText.TelemetryRetention,
                StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void PrivacyNotice_CoversExactlyTheTwentyFourOfficialEuLanguages() =>
        Assert.Equal(
            OfficialEuLanguages.Order(StringComparer.Ordinal),
            PrivacyNoticeTranslations.SupportedLanguages.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Languages))]
    public void EveryOfficialLanguage_HasEveryPrivacyNoticeString(string language)
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);

            var notice = PrivacyNoticeTranslations.Current;

            AssertAllFilled(notice);
            // The articles the notice cites, and the figures of the key renewal, are in every language.
            Assert.Contains("13", notice.Intro, StringComparison.Ordinal);
            Assert.Contains("45", notice.Transfer, StringComparison.Ordinal);
            Assert.Contains("46", notice.Transfer, StringComparison.Ordinal);
            Assert.Contains("77", notice.Complaint, StringComparison.Ordinal);
            Assert.Contains("12", notice.AudienceSignedInRecognition, StringComparison.Ordinal);
            Assert.Contains("31", notice.AudienceSignedInRecognition, StringComparison.Ordinal);
            Assert.Contains("HMAC", notice.AudienceData, StringComparison.Ordinal);
            Assert.Contains("Global Privacy Control", notice.AudienceObjection, StringComparison.Ordinal);
            Assert.Contains("Do Not Track", notice.AudienceDoNotTrack, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void PrivacyNotice_DiffersFromEnglishInEveryOtherLanguage()
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            var english = PrivacyNoticeTranslations.Current;
            foreach (var language in OfficialEuLanguages.Where(item => item != "en"))
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
                var notice = PrivacyNoticeTranslations.Current;
                Assert.NotEqual(english.Rights, notice.Rights);
                Assert.NotEqual(english.Transfer, notice.Transfer);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void PrivacyNotice_FallsBackToEnglishForALanguageThePackageDoesNotCover()
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja");

            Assert.Equal("Privacy notice", PrivacyNoticeTranslations.Current.Title);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void FixedStatements_FallBackToEnglishForALanguageThePackageDoesNotCover()
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja");

            Assert.Equal("Audience statistics of this site only.", PrivacyFixedTranslations.Current.Purpose);
            Assert.Equal("Legitimate interest (Article 6(1)(f) GDPR).", PrivacyFixedTranslations.Current.LegalBasis);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    private static void AssertAllFilled(object record)
    {
        foreach (var property in record.GetType().GetProperties()
                     .Where(item => item.PropertyType == typeof(string)))
            Assert.False(
                string.IsNullOrWhiteSpace((string?)property.GetValue(record)),
                $"{record.GetType().Name}.{property.Name} is empty.");
    }
}
