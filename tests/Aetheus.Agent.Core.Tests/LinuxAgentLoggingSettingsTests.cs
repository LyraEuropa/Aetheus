// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// Audit L-2 (2026-12-06, Aetheus.Agent.Linux): under systemd the Linux agent's console goes to the journal. Its
/// settings keep the agent's own lines (the installer proves enrollment from them) but not the four HTTP client lines
/// each control-plane request writes at Information, nor the retry pipeline's: polling every 10 s and a heartbeat
/// every 30 s made that some 46 000 journal lines a day. Both the settings shipped in the agent archive and the ones
/// the installer renders on the host are read through the real console provider.
/// </summary>
public sealed class LinuxAgentLoggingSettingsTests
{
    public static TheoryData<string> SettingsFiles =>
    [
        Path.Combine("src", "Aetheus.Agent.Linux", "appsettings.json"),
        Path.Combine("deploy", "agent-host-config", "agent", "appsettings.json"),
    ];

    [Theory]
    [MemberData(nameof(SettingsFiles))]
    public void ConsoleKeepsAgentLinesAndDropsHttpChatter(string settingsFile)
    {
        using var factory = CreateConsoleFactory(settingsFile);

        Assert.True(factory.CreateLogger("Aetheus.Agent.Core.Services.EnrollmentService").IsEnabled(LogLevel.Information));
        Assert.True(factory.CreateLogger("Aetheus.Agent.Core.Workers.HeartbeatService").IsEnabled(LogLevel.Information));
        Assert.False(factory.CreateLogger("System.Net.Http.HttpClient.AetheusServer.LogicalHandler").IsEnabled(LogLevel.Information));
        Assert.False(factory.CreateLogger("System.Net.Http.HttpClient.AetheusServer.ClientHandler").IsEnabled(LogLevel.Information));
        Assert.True(factory.CreateLogger("System.Net.Http.HttpClient.AetheusServer.ClientHandler").IsEnabled(LogLevel.Warning));
        Assert.False(factory.CreateLogger("Polly").IsEnabled(LogLevel.Information));
    }

    private static ILoggerFactory CreateConsoleFactory(string settingsFile)
    {
        // The installer template carries #{...}# placeholders in the Aetheus section only; the Logging section is
        // plain JSON, so it is read on its own.
        var text = File.ReadAllText(Path.Combine(RepositoryScan.Root, settingsFile));
        var logging = text[text.IndexOf("\"Logging\"", StringComparison.Ordinal)..];
        var json = "{" + logging[..(MatchingBrace(logging) + 1)] + "}";
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        return LoggerFactory.Create(builder => builder
            .AddConfiguration(configuration.GetSection("Logging"))
            .AddConsole());
    }

    // Index of the brace closing the first object that opens in text.
    private static int MatchingBrace(string text)
    {
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}' && --depth == 0) return i;
        }
        throw new InvalidOperationException("The Logging section is not closed.");
    }
}
