// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel;
using Aetheus.Agent.Windows.Collectors;
using Aetheus.Agent.Windows.Executors;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Aetheus.Agent.Core.Tests;

/// <summary>The Windows agent's decisions, run on every OS from its platform-independent files (audit 2026-12-06,
/// Aetheus.Agent.Windows W-1 to W-4 and M-1).</summary>
public sealed class WindowsAgentDecisionTests
{
    // W-1: the server replaces its stored list with the reported one, so a service that cannot be read must fail the
    // collection (the heartbeat then keeps the last complete list) instead of vanishing from a partial list.
    [Fact]
    public void ServiceInventory_UnreadableStatus_FailsTheWholeCollection()
    {
        var entries = new IWindowsServiceEntry[]
        {
            new FakeEntry("Dnscache", "Running", isRunning: true, isDisabled: false),
            new FakeEntry("Gone", statusError: new InvalidOperationException("Service Gone was not found on computer '.'.")),
            new FakeEntry("W32Time", "Stopped", isRunning: false, isDisabled: false)
        };

        var ex = Assert.Throws<InvalidOperationException>(() => WindowsServiceInventory.Build(entries, (_, _) => { }));

        Assert.Contains("'Gone'", ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public void ServiceInventory_AccessDeniedOnStatus_FailsTheWholeCollection()
    {
        var entries = new IWindowsServiceEntry[]
        {
            new FakeEntry("Locked", statusError: new Win32Exception(5))
        };

        Assert.Throws<InvalidOperationException>(() => WindowsServiceInventory.Build(entries, (_, _) => { }));
    }

    [Fact]
    public void ServiceInventory_UnreadableStartType_KeepsTheServiceAsNotManageable()
    {
        var reported = new List<string>();
        var entries = new IWindowsServiceEntry[]
        {
            new FakeEntry("Dnscache", "Running", isRunning: true, isDisabled: false),
            new FakeEntry("Restricted", "Running", isRunning: true, startTypeError: new InvalidOperationException("Access is denied.")),
            new FakeEntry("Fax", "Stopped", isRunning: false, isDisabled: true)
        };

        var services = WindowsServiceInventory.Build(entries, (name, _) => reported.Add(name));

        Assert.Equal(["Dnscache", "Restricted", "Fax"], services.Select(s => s.Name));
        Assert.All(services, s => Assert.Equal(ServiceType.WindowsService, s.Type));
        Assert.True(services[0].IsManageable);
        Assert.True(services[0].IsRunning);
        Assert.Equal("Running", services[0].Status);
        Assert.False(services[1].IsManageable);
        Assert.True(services[1].IsRunning);
        Assert.False(services[2].IsManageable);
        Assert.False(services[2].IsRunning);
        Assert.Equal(["Restricted"], reported);
    }

    [Fact]
    public void ServiceInventory_UnexpectedException_IsNotSwallowed()
    {
        var entries = new IWindowsServiceEntry[]
        {
            new FakeEntry("Odd", "Running", isRunning: true, startTypeError: new FormatException("bug"))
        };

        Assert.Throws<FormatException>(() => WindowsServiceInventory.Build(entries, (_, _) => { }));
    }

    // W-2: a timed-out probe is not an absence; it is never cached, and the fallback is reported once.
    [Fact]
    public void PowerShell_TimedOutProbe_IsRetriedOnTheNextStep()
    {
        var results = new Queue<PowerShellProbeResult>([PowerShellProbeResult.TimedOut, PowerShellProbeResult.Available]);
        var probes = 0;
        var selection = new PowerShellSelection(() => { probes++; return results.Dequeue(); });

        var first = selection.Resolve();
        var second = selection.Resolve();
        var third = selection.Resolve();

        Assert.Equal(PowerShellSelection.WindowsPowerShell, first.Shell);
        Assert.True(first.ReportFallback);
        Assert.Equal(PowerShellSelection.PowerShell7, second.Shell);
        Assert.False(second.ReportFallback);
        Assert.Equal(PowerShellSelection.PowerShell7, third.Shell);
        Assert.Equal(2, probes);
    }

    [Fact]
    public void PowerShell_RepeatedTimeouts_ReportTheFallbackOnce()
    {
        var selection = new PowerShellSelection(() => PowerShellProbeResult.TimedOut);

        var choices = Enumerable.Range(0, 3).Select(_ => selection.Resolve()).ToList();

        Assert.All(choices, c => Assert.Equal(PowerShellSelection.WindowsPowerShell, c.Shell));
        Assert.Equal([true, false, false], choices.Select(c => c.ReportFallback));
    }

    [Fact]
    public void PowerShell_DefinitiveAbsence_IsCachedAndReportedOnce()
    {
        var probes = 0;
        var selection = new PowerShellSelection(() => { probes++; return PowerShellProbeResult.Unavailable; });

        var first = selection.Resolve();
        var second = selection.Resolve();

        Assert.Equal(PowerShellSelection.WindowsPowerShell, first.Shell);
        Assert.Equal(PowerShellProbeResult.Unavailable, first.Probe);
        Assert.True(first.ReportFallback);
        Assert.Equal(PowerShellSelection.WindowsPowerShell, second.Shell);
        Assert.False(second.ReportFallback);
        Assert.Equal(1, probes);
    }

    [Fact]
    public void PowerShell_Available_IsCached()
    {
        var probes = 0;
        var selection = new PowerShellSelection(() => { probes++; return PowerShellProbeResult.Available; });

        Assert.Equal(PowerShellSelection.PowerShell7, selection.Resolve().Shell);
        Assert.Equal(PowerShellSelection.PowerShell7, selection.Resolve().Shell);
        Assert.Equal(1, probes);
    }

    // W-3: a step never loads the machine or service-account PowerShell profiles.
    [Fact]
    public void PowerShell_StepArguments_SkipProfilesAndEndWithTheCommand()
    {
        var arguments = PowerShellSelection.CommandArguments("Write-Output 'a b'");

        Assert.Contains("-NoProfile", arguments);
        Assert.Contains("-NonInteractive", arguments);
        Assert.Equal(["-Command", PowerShellSelection.Utf8Prelude + "Write-Output 'a b'"], arguments.TakeLast(2));
    }

    // O-16: PowerShell and the agent agree on UTF-8 for a step's text, on both streams.
    [Fact]
    public void PowerShell_StepStartInfo_ReadsBothStreamsAsUtf8WithoutBom()
    {
        var startInfo = PowerShellSelection.StartInfo(PowerShellSelection.PowerShell7, "exit 0");

        Assert.Equal(65001, startInfo.StandardOutputEncoding?.CodePage);
        Assert.Equal(65001, startInfo.StandardErrorEncoding?.CodePage);
        Assert.Empty(startInfo.StandardOutputEncoding!.GetPreamble());
        Assert.StartsWith("[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)", startInfo.ArgumentList[^1], StringComparison.Ordinal);
    }

    // W-4: the shipped appsettings.json keeps the agent's own lines (the installer proves enrollment from them, ADR-064)
    // in the Event Log, but not the four HTTP client lines per request nor the retry pipeline's.
    [Theory]
    [InlineData("Aetheus.Agent.Core.Services.EnrollmentService", LogLevel.Information, true)]
    [InlineData("Aetheus.Agent.Core.Workers.HeartbeatService", LogLevel.Information, true)]
    [InlineData("System.Net.Http.HttpClient.AetheusServer.LogicalHandler", LogLevel.Information, false)]
    [InlineData("System.Net.Http.HttpClient.AetheusServer.ClientHandler", LogLevel.Information, false)]
    [InlineData("System.Net.Http.HttpClient.AetheusServer.ClientHandler", LogLevel.Warning, true)]
    [InlineData("Polly", LogLevel.Information, false)]
    public void ShippedSettings_EventLogKeepsAgentLinesAndDropsHttpChatter(string category, LogLevel level, bool expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(RepositoryScan.Root, "src", "Aetheus.Agent.Windows", "appsettings.json"), optional: false)
            .Build();
        using var factory = LoggerFactory.Create(builder => builder
            .AddConfiguration(configuration.GetSection("Logging"))
            .AddProvider(new EventLogAliasProvider()));

        Assert.Equal(expected, factory.CreateLogger(category).IsEnabled(level));
    }

    private sealed class FakeEntry : IWindowsServiceEntry
    {
        private readonly string _status;
        private readonly bool _isRunning;
        private readonly bool _isDisabled;
        private readonly Exception? _statusError;
        private readonly Exception? _startTypeError;

        public FakeEntry(string name, string status = "Running", bool isRunning = true, bool isDisabled = false,
            Exception? statusError = null, Exception? startTypeError = null)
        {
            Name = name;
            _status = status;
            _isRunning = isRunning;
            _isDisabled = isDisabled;
            _statusError = statusError;
            _startTypeError = startTypeError;
        }

        public string Name { get; }
        public string Status => _statusError is null ? _status : throw _statusError;
        public bool IsRunning => _statusError is null ? _isRunning : throw _statusError;
        public bool IsDisabled => _startTypeError is null ? _isDisabled : throw _startTypeError;
    }

    // Enabled for every level, so only the configured filter decides.
    private sealed class EnabledLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }
    }

    // Stands for EventLogLoggerProvider (Windows-only): the filter rules apply by provider alias.
    [ProviderAlias("EventLog")]
    private sealed class EventLogAliasProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new EnabledLogger();

        public void Dispose()
        {
        }
    }
}
