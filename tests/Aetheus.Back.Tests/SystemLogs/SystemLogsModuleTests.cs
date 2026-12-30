// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.SystemLogs;
using LyraEuropa.Diagnostics;
using LyraEuropa.Diagnostics.Logs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Aetheus.Back.Tests.SystemLogs;

/// <summary>The module hands the LyraEuropa.Diagnostics journal the folder the Aetheus file logger writes to, the
/// same configuration key for both, and keeps the settings the host's own configuration gives.</summary>
public sealed class SystemLogsModuleTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"aetheus_module_{Guid.NewGuid():N}");

    public SystemLogsModuleTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, true);

    private ServiceProvider Build(params (string Key, string? Value)[] settings)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.ContentRootPath.Returns(_directory);
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(environment)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings.Select(setting => KeyValuePair.Create(setting.Key, setting.Value))).Build())
            .AddSystemLogsModule()
            .BuildServiceProvider();
    }

    [Fact]
    public async Task TheJournal_ReadsTheFolderOfTheFileLoggerSetting()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "aetheus-test.json"), "{}", TestContext.Current.CancellationToken);
        using var provider = Build(("Logging:FileLog:Directory", _directory));
        using var scope = provider.CreateScope();

        var files = await scope.ServiceProvider.GetRequiredService<ILogJournal>().ListFilesAsync(TestContext.Current.CancellationToken);

        Assert.Equal("aetheus-test.json", Assert.Single(files).Name);
    }

    [Fact]
    public void WithoutASetting_TheJournalReadsTheLogsFolderNextToTheApplication()
    {
        using var provider = Build();

        var options = provider.GetRequiredService<IOptions<LogsOptions>>().Value;

        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "logs"), options.Directory);
        Assert.Equal(SystemLogsModuleExtensions.MaxBytesRead, options.MaxBytesRead);
    }

    [Fact]
    public void TheLyraLogsSection_StillOverridesTheFolderAndTheReadCap()
    {
        using var provider = Build(
            ("Logging:FileLog:Directory", _directory),
            ("LyraLogs:Directory", Path.Combine(_directory, "elsewhere")),
            ("LyraLogs:MaxBytesRead", "1048576"));

        var options = provider.GetRequiredService<IOptions<LogsOptions>>().Value;

        Assert.Equal(Path.Combine(_directory, "elsewhere"), options.Directory);
        Assert.Equal(1_048_576, options.MaxBytesRead);
    }

    [Fact]
    public void TheFormerSectionName_IsStillRead()
    {
        using var provider = Build(
            ("Logging:FileLog:Directory", _directory),
            ("OmniLogs:Directory", Path.Combine(_directory, "former")),
            ("OmniLogs:MaxBytesRead", "2097152"),
            ("OmniPerformance:SlowestCount", "7"));

        var options = provider.GetRequiredService<IOptions<LogsOptions>>().Value;

        Assert.Equal(Path.Combine(_directory, "former"), options.Directory);
        Assert.Equal(2_097_152, options.MaxBytesRead);
        Assert.Equal(7, provider.GetRequiredService<IOptions<PerformanceOptions>>().Value.SlowestCount);
    }

    [Fact]
    public void TheNewSectionName_WinsOverTheFormerOne()
    {
        using var provider = Build(
            ("OmniLogs:MaxBytesRead", "2097152"),
            ("LyraLogs:MaxBytesRead", "1048576"));

        Assert.Equal(1_048_576, provider.GetRequiredService<IOptions<LogsOptions>>().Value.MaxBytesRead);
    }
}
