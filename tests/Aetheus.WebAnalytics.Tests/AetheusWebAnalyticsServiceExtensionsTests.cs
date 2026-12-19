// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aetheus.WebAnalytics.Tests;

[Collection(EnvironmentVariableCollection.Name)]
public sealed class AetheusWebAnalyticsServiceExtensionsTests : IDisposable
{
    private static readonly string[] NoticeVariables =
    [
        "AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_NAME",
        "AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_COUNTRY",
        "AETHEUS_WEB_ANALYTICS_SERVER_LOG_RETENTION_DAYS"
    ];

    private readonly Dictionary<string, string?> _originalNoticeVariables =
        NoticeVariables.ToDictionary(name => name, Environment.GetEnvironmentVariable);

    private readonly string? _originalEnabled =
        Environment.GetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_ENABLED");

    private readonly string? _originalController =
        Environment.GetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME");

    private readonly string? _originalContact =
        Environment.GetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_CONTACT");

    private readonly string? _originalHosting =
        Environment.GetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_HOSTING_DESCRIPTION");

    public AetheusWebAnalyticsServiceExtensionsTests()
    {
        // A variable set on the machine must not leak into the default-value assertions.
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME", null);
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_CONTACT", null);
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_HOSTING_DESCRIPTION", null);
        foreach (var name in NoticeVariables)
            Environment.SetEnvironmentVariable(name, null);
    }

    [Fact]
    public void AddAetheusWebAnalytics_NoticeVariablesOverrideTheConfiguration()
    {
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_ENABLED", "true");
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_NAME", "Variable Hosting");
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_COUNTRY", "de");
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_SERVER_LOG_RETENTION_DAYS", "21");
        var services = new ServiceCollection();

        services.AddAetheusWebAnalytics(ValidConfiguration(
            ("Aetheus:WebAnalytics:HostingProviderName", "Configured Hosting"),
            ("Aetheus:WebAnalytics:HostingProviderCountry", "US"),
            ("Aetheus:WebAnalytics:ServerLogRetentionDays", "90")));

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<AetheusWebAnalyticsOptions>();
        Assert.Equal("Variable Hosting", options.HostingProviderName);
        Assert.Equal("de", options.HostingProviderCountry);
        Assert.Equal(21, options.ServerLogRetentionDays);
    }

    [Fact]
    public void AddAetheusWebAnalytics_NoticeValuesComeFromTheConfigurationWithoutVariables()
    {
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_ENABLED", "true");
        // A retention that is not a positive whole number counts as absent.
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_SERVER_LOG_RETENTION_DAYS", "two weeks");
        var services = new ServiceCollection();

        services.AddAetheusWebAnalytics(ValidConfiguration(
            ("Aetheus:WebAnalytics:EnablePrivacyNoticePage", "true"),
            ("Aetheus:WebAnalytics:ControllerName", "Configured Controller"),
            ("Aetheus:WebAnalytics:Contact", "configured@example.invalid"),
            ("Aetheus:WebAnalytics:HostingProviderName", "Configured Hosting"),
            ("Aetheus:WebAnalytics:HostingProviderCountry", "FR"),
            ("Aetheus:WebAnalytics:ServerLogRetentionDays", "90"),
            ("Aetheus:WebAnalytics:HostCookies:0:Name", ".AspNetCore.Culture"),
            ("Aetheus:WebAnalytics:HostCookies:0:Purpose", "Remembers the chosen language."),
            ("Aetheus:WebAnalytics:HostCookies:0:LifetimeDays", "365"),
            ("Aetheus:WebAnalytics:HostCookies:1:Name", ".AspNetCore.Antiforgery.portfolio"),
            ("Aetheus:WebAnalytics:HostCookies:1:Purpose", "Protects the contact form.")));

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<AetheusWebAnalyticsOptions>();
        Assert.Equal(90, options.ServerLogRetentionDays);
        Assert.Equal(2, options.HostCookies.Count);
        Assert.Equal(365, options.HostCookies[0].LifetimeDays);
        Assert.Null(options.HostCookies[1].LifetimeDays);
        Assert.Empty(options.MissingPrivacyNoticeVariables);
        Assert.True(options.IsPrivacyNoticeServed);
    }

    [Fact]
    public void AddAetheusWebAnalytics_NoticeWithoutItsValuesStartsButIsNotServed()
    {
        // Never "false": a parallel page test of another class would see its measurement switched off.
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_ENABLED", null);
        var services = new ServiceCollection();

        services.AddAetheusWebAnalytics(Configuration(("Aetheus:WebAnalytics:EnablePrivacyNoticePage", "true")));

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<AetheusWebAnalyticsOptions>();
        Assert.False(options.IsPrivacyNoticeServed);
        Assert.Equal(
            [
                "AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME",
                "AETHEUS_WEB_ANALYTICS_CONTACT",
                "AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_NAME",
                "AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_COUNTRY",
                "AETHEUS_WEB_ANALYTICS_SERVER_LOG_RETENTION_DAYS"
            ],
            options.MissingPrivacyNoticeVariables);
    }

    [Fact]
    public void AudiencePage_OfA140Host_KeepsItsHostingDescription()
    {
        var options = new AetheusWebAnalyticsOptions
        {
            HostingDescription = "Self-hosted in the European Union",
            HostingProviderName = "Example Hosting SAS",
            HostingProviderCountry = "FR"
        };

        Assert.Equal("Self-hosted in the European Union", options.EffectiveHostingDescription);
    }

    [Fact]
    public void AudiencePage_WithoutDescription_ShowsTheHostingProvider()
    {
        var options = new AetheusWebAnalyticsOptions
        {
            ControllerName = "Controller",
            Contact = "contact@example.invalid",
            HostingProviderName = "Example Hosting SAS",
            HostingProviderCountry = "fr"
        };

        Assert.Equal("Example Hosting SAS (FR)", options.EffectiveHostingDescription);
        Assert.Empty(options.MissingPrivacyVariables);
    }

    [Theory]
    [InlineData("14", "90", 0, 14)]
    [InlineData("", "90", 0, 90)]
    [InlineData("-3", "abc", 0, 0)]
    [InlineData(null, null, 7, 7)]
    public void ResolvePositiveInt_PrefersAPositiveVariableThenTheConfigurationThenTheDefault(
        string? variable, string? configured, int packageDefault, int expected) =>
        Assert.Equal(
            expected,
            AetheusWebAnalyticsServiceExtensions.ResolvePositiveInt(variable, configured, packageDefault));

    [Fact]
    public void AddAetheusWebAnalytics_Disabled_RegistersNoExporter()
    {
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_ENABLED", null);
        var services = new ServiceCollection();

        services.AddAetheusWebAnalytics(Configuration(("Aetheus:WebAnalytics:Enabled", "false")));

        using var provider = services.BuildServiceProvider();
        Assert.False(provider.GetRequiredService<AetheusWebAnalyticsOptions>().Enabled);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(AnalyticsExportQueue));
    }

    [Fact]
    public void AddAetheusWebAnalytics_Enabled_IsIdempotentAndKeepsPrivacyPageExplicit()
    {
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_ENABLED", "true");
        var services = new ServiceCollection();
        var configuration = ValidConfiguration();

        services.AddAetheusWebAnalytics(configuration);
        var count = services.Count;
        services.AddAetheusWebAnalytics(configuration);

        Assert.Equal(count, services.Count);
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<AetheusWebAnalyticsOptions>();
        Assert.True(options.Enabled);
        Assert.False(options.EnablePrivacyPage);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(AnalyticsExportQueue));
    }

    [Fact]
    public void AddAetheusWebAnalytics_PrivacyPageWithoutTheThreeValuesStartsButIsNotServed()
    {
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_ENABLED", "true");
        var services = new ServiceCollection();

        services.AddAetheusWebAnalytics(ValidConfiguration(
            ("Aetheus:WebAnalytics:EnablePrivacyPage", "true")));

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<AetheusWebAnalyticsOptions>();
        Assert.True(options.EnablePrivacyPage);
        Assert.False(options.IsPrivacyPageServed);
        Assert.Equal(
            [
                "AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME",
                "AETHEUS_WEB_ANALYTICS_CONTACT",
                "AETHEUS_WEB_ANALYTICS_HOSTING_DESCRIPTION"
            ],
            options.MissingPrivacyVariables);
    }

    [Fact]
    public void AddAetheusWebAnalytics_EachVariableOverridesItsPackageDefault()
    {
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_ENABLED", "true");
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME", "Variable Controller");
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_CONTACT", "variable@example.invalid");
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_HOSTING_DESCRIPTION", "Variable Host");
        var services = new ServiceCollection();

        services.AddAetheusWebAnalytics(ValidConfiguration(
            ("Aetheus:WebAnalytics:EnablePrivacyPage", "true"),
            ("Aetheus:WebAnalytics:ControllerName", "Configured Controller")));

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<AetheusWebAnalyticsOptions>();
        Assert.Equal("Variable Controller", options.ControllerName);
        Assert.Equal("variable@example.invalid", options.Contact);
        Assert.Equal("Variable Host", options.HostingDescription);
        Assert.Empty(options.MissingPrivacyVariables);
        Assert.True(options.IsPrivacyPageServed);
    }

    [Fact]
    public void AddAetheusWebAnalytics_EmptyVariablesKeepThePackageDefaults()
    {
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_ENABLED", "true");
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME", "");
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_CONTACT", "   ");
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_HOSTING_DESCRIPTION", "");
        var services = new ServiceCollection();

        services.AddAetheusWebAnalytics(ValidConfiguration(
            ("Aetheus:WebAnalytics:EnablePrivacyPage", "true")));

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<AetheusWebAnalyticsOptions>();
        Assert.Equal(AetheusWebAnalyticsDefaults.ControllerName, options.ControllerName);
        Assert.Equal(AetheusWebAnalyticsDefaults.Contact, options.Contact);
        Assert.Equal(AetheusWebAnalyticsDefaults.HostingDescription, options.HostingDescription);
    }

    [Theory]
    [InlineData("from variable", "from config", "package default", "from variable")]
    [InlineData("", "from config", "package default", "from config")]
    [InlineData("  ", null, "package default", "package default")]
    [InlineData(null, "", "package default", "package default")]
    [InlineData(null, null, "", "")]
    public void ResolveText_PrefersTheVariableThenTheConfigurationThenTheDefault(
        string? variable, string? configured, string packageDefault, string expected) =>
        Assert.Equal(
            expected,
            AetheusWebAnalyticsServiceExtensions.ResolveText(variable, configured, packageDefault));

    [Fact]
    public async Task AddAetheusWebAnalytics_TheAnalyticsClientWritesNoRequestLinesIntoTheHostLogs()
    {
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_ENABLED", "true");
        var categories = new System.Collections.Concurrent.ConcurrentBag<string>();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging
            .SetMinimumLevel(LogLevel.Trace)
            .AddProvider(new CategoryRecordingLoggerProvider(categories)));
        services.AddAetheusWebAnalytics(ValidConfiguration());
        services.AddHttpClient("aetheus-web-analytics")
            .ConfigurePrimaryHttpMessageHandler(() => new NoContentHandler());

        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("aetheus-web-analytics");
        using var response = await client.PostAsync(
            new Uri("https://aetheus.example/api/ingest/web-analytics/v1/heartbeat"), null, TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode);
        Assert.DoesNotContain(categories, category => category.StartsWith("System.Net.Http.HttpClient.", StringComparison.Ordinal));
    }

    private sealed class NoContentHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));
    }

    private sealed class CategoryRecordingLoggerProvider(System.Collections.Concurrent.ConcurrentBag<string> categories)
        : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CategoryLogger(categoryName, categories);

        public void Dispose() { }

        private sealed class CategoryLogger(string category, System.Collections.Concurrent.ConcurrentBag<string> categories)
            : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId,
                TState state, Exception? exception, Func<TState, Exception?, string> formatter) => categories.Add(category);
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_ENABLED", _originalEnabled);
        Environment.SetEnvironmentVariable(
            "AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME", _originalController);
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_CONTACT", _originalContact);
        Environment.SetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_HOSTING_DESCRIPTION", _originalHosting);
        foreach (var (name, value) in _originalNoticeVariables)
            Environment.SetEnvironmentVariable(name, value);
    }

    private static IConfiguration ValidConfiguration(params (string Key, string Value)[] overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["Aetheus:WebAnalytics:Enabled"] = "true",
            ["Aetheus:WebAnalytics:ApplicationId"] = "42",
            ["Aetheus:WebAnalytics:SiteId"] = "portfolio-prod",
            ["Aetheus:WebAnalytics:IngestEndpoint"] =
                "https://aetheus.example/api/ingest/web-analytics/v1/events",
            ["Aetheus:WebAnalytics:IngestKey"] = "ingest-secret",
            ["Aetheus:WebAnalytics:PseudonymizationKey"] =
                "0123456789abcdef0123456789abcdef"
        };
        foreach (var (key, value) in overrides)
            values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(item => item.Key, item => (string?)item.Value))
            .Build();
}
