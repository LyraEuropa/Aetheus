// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// Checks the deployed application version once as soon as it is started (a tab shown after a deployment
/// is told at once), then every <see cref="Interval"/> until a new one is found or the monitor is
/// disposed. A check that fails never ends the loop: an expected failure (network, timeout,
/// unreadable settings) leaves a Debug line, any other one a Warning, and the next interval checks again.
/// </summary>
internal sealed class ApplicationVersionMonitor(
    IHttpClientFactory httpFactory,
    Uri baseAddress,
    string currentVersion,
    Func<Task> onNewVersionAvailable,
    ILogger logger,
    TimeProvider? clock = null) : IDisposable
{
    /// <summary>Time between two checks.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly CancellationTokenSource _cts = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The check loop once started: it ends when a new version was announced or on dispose.</summary>
    internal Task Running { get; private set; } = Task.CompletedTask;

    public void Start() => Running = RunAsync(_cts.Token);

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }

    public static async Task<bool> CheckAsync(
        HttpClient http,
        string currentVersion,
        Func<Task> onNewVersionAvailable,
        CancellationToken ct)
    {
        var json = await http.GetStringAsync($"appsettings.json?_={Environment.TickCount64}", ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("App", out var appSection)
            || !appSection.TryGetProperty("Version", out var versionProperty))
            return false;

        var remoteVersion = versionProperty.GetString();
        if (string.IsNullOrEmpty(remoteVersion) || remoteVersion == currentVersion)
            return false;

        await onNewVersionAvailable();
        return true;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var http = httpFactory.CreateClient();
        http.BaseAddress = baseAddress;
        var firstCheck = true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // The first pass checks at once; every later pass (after a failed check too) waits the interval.
                if (!firstCheck)
                    await Task.Delay(Interval, _clock, ct);
                firstCheck = false;
                if (await CheckAsync(http, currentVersion, onNewVersionAvailable, ct))
                    return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
            {
                // A transient network error (or a timed-out read) is retried on the next interval.
                logger.LogReadKept(ex, "deployed application version");
            }
            catch (Exception ex)
            {
                // Not an ordinary failure (the new-version callback threw, or something cancelled the check
                // while the monitor is still alive): reported, and the next interval checks again so the
                // reader is still told about a new version.
                logger.LogWarning(ex, "Unexpected failure of the application version check; retried on the next interval");
            }
        }
    }
}
