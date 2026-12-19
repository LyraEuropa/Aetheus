// SPDX-License-Identifier: EUPL-1.2
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Aetheus.Agent.Core.Operations;

/// <param name="modsEnabledPath">Where Apache lists its enabled modules (<c>&lt;module&gt;.load</c>).</param>
/// <param name="enableModule">Enables one module through the root-owned module helper, which checks the current
/// configuration and restarts Apache (R-119).</param>
/// <param name="preflight">What the set must not do, checked before anything changes (P8c).</param>
internal sealed class ApacheConfigSetApplier(
    string sitesAvailablePath,
    string sitesEnabledPath,
    Func<string, string, FileSystemInfo> createSiteSymbolicLink,
    Func<OperationKind, int, Func<string, TaskLogLevel, Task>, CancellationToken, Task<ExecutorResult>> runPrivilegedOperation,
    bool platformOverride,
    string modsEnabledPath,
    Func<string, int, Func<string, TaskLogLevel, Task>, CancellationToken, Task<ExecutorResult>> enableModule,
    ApacheConfigSetPreflight preflight)
{
    internal async Task<ExecutorResult> ApplyAsync(
        IReadOnlyDictionary<string, string> envVars,
        int timeoutSeconds,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken ct)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && !platformOverride)
        {
            await onOutput("Apache operations are only supported on Linux", TaskLogLevel.Error).ConfigureAwait(false);
            return new ExecutorResult(-1, false);
        }
        if (!Directory.Exists(sitesAvailablePath) || !Directory.Exists(sitesEnabledPath))
        {
            await onOutput("Apache sites-available/sites-enabled directories were not found.", TaskLogLevel.Error)
                .ConfigureAwait(false);
            return new ExecutorResult(-1, false);
        }
        if (!TryDecodeConfigSet(envVars, out var files, out var error))
        {
            await onOutput(error, TaskLogLevel.Error).ConfigureAwait(false);
            return new ExecutorResult(-1, false);
        }

        // Before anything changes, the module included: a file the agent may not replace, a name another enabled site
        // already answers, or a virtual host the set would drop stops the step with the host untouched (P8c).
        if (await FindRefusalAsync(files, onOutput, ct).ConfigureAwait(false) is { } refusal)
        {
            await onOutput(refusal, TaskLogLevel.Error).ConfigureAwait(false);
            return new ExecutorResult(-1, false);
        }

        // Before anything is written: a module that cannot be enabled stops the step with the previous set untouched.
        var modules = await EnableRequiredModulesAsync(files.Values, timeoutSeconds, onOutput, ct).ConfigureAwait(false);
        if (modules.ExitCode != 0) return modules;

        Dictionary<string, ApacheConfigSnapshot> snapshots;
        try
        {
            snapshots = files.Keys.ToDictionary(name => name, CaptureSnapshot, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await onOutput($"Could not snapshot the current Apache configuration: {ex.Message}", TaskLogLevel.Error)
                .ConfigureAwait(false);
            return new ExecutorResult(-1, false);
        }

        // P8c: what the writes really changed, so a failure before the first change says so and restores nothing, and
        // a restore only puts back the entries it has to (a root-owned entry left untouched is never deleted).
        var changes = new ApacheConfigChanges();
        try
        {
            foreach (var (name, content) in files)
                await WriteAndEnableAsync(name, content, changes, ct).ConfigureAwait(false);

            var configTest = await runPrivilegedOperation(
                OperationKind.ApacheTestConfig, timeoutSeconds, onOutput, ct).ConfigureAwait(false);
            if (configTest.ExitCode != 0)
            {
                await onOutput("Apache config test failed; restoring the previous configuration set.", TaskLogLevel.Error)
                    .ConfigureAwait(false);
                await RestoreAndReloadAsync(snapshots, changes, timeoutSeconds, onOutput).ConfigureAwait(false);
                return configTest;
            }

            var reload = await runPrivilegedOperation(
                OperationKind.ApacheReload, timeoutSeconds, onOutput, ct).ConfigureAwait(false);
            if (reload.ExitCode != 0)
            {
                await onOutput("Apache reload failed; restoring the previous configuration set.", TaskLogLevel.Error)
                    .ConfigureAwait(false);
                await RestoreAndReloadAsync(snapshots, changes, timeoutSeconds, onOutput).ConfigureAwait(false);
                return reload;
            }

            await onOutput($"Applied {files.Count} Apache configuration file(s) transactionally.", TaskLogLevel.Info)
                .ConfigureAwait(false);
            return reload;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (changes.IsEmpty)
            {
                await onOutput(
                    $"Apache configuration apply failed before anything was changed: {ex.Message}. The host's Apache configuration is untouched.",
                    TaskLogLevel.Error).ConfigureAwait(false);
                return new ExecutorResult(-1, false);
            }
            await onOutput($"Apache configuration apply failed: {ex.Message}. Restoring the previous set.", TaskLogLevel.Error)
                .ConfigureAwait(false);
            await RestoreAndReloadAsync(snapshots, changes, timeoutSeconds, onOutput).ConfigureAwait(false);
            return new ExecutorResult(-1, false);
        }
        catch
        {
            // Cancellation (or any other failure) after the first write would otherwise leave a
            // partial, untested set on disk for the next Apache restart to load.
            if (changes.IsEmpty)
            {
                await onOutput("Apache configuration apply was interrupted before anything was changed.", TaskLogLevel.Error)
                    .ConfigureAwait(false);
                throw;
            }
            await onOutput("Apache configuration apply was interrupted; restoring the previous set.", TaskLogLevel.Error)
                .ConfigureAwait(false);
            await RestoreAndReloadAsync(snapshots, changes, timeoutSeconds, onOutput).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<string?> FindRefusalAsync(
        Dictionary<string, byte[]> files, Func<string, TaskLogLevel, Task> onOutput, CancellationToken ct)
    {
        try
        {
            return await preflight.FindRefusalAsync(files, onOutput, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Could not read the current Apache configuration to check the set against it: {ex.Message}. "
                + "Nothing on the host was changed.";
        }
    }

    /// <summary>Enables each module the set needs (<see cref="ApacheRequiredModules"/>) that is not enabled yet. With no
    /// mods-enabled directory the host's layout is not Debian's: nothing is enabled, it is said, and the configuration
    /// test that follows stays the judge.</summary>
    private async Task<ExecutorResult> EnableRequiredModulesAsync(
        IEnumerable<byte[]> files, int timeoutSeconds, Func<string, TaskLogLevel, Task> onOutput, CancellationToken ct)
    {
        var required = ApacheRequiredModules.For(files);
        if (required.Count == 0) return new ExecutorResult(0, false);
        if (!Directory.Exists(modsEnabledPath))
        {
            await onOutput(
                $"{modsEnabledPath} was not found: the Apache modules {string.Join(", ", required)} the configuration set needs could not be checked.",
                TaskLogLevel.Warning).ConfigureAwait(false);
            return new ExecutorResult(0, false);
        }

        foreach (var module in required.Where(module => !File.Exists(Path.Combine(modsEnabledPath, module + ".load"))))
        {
            await onOutput($"The configuration set needs the Apache module {module}, which is not enabled: enabling it.", TaskLogLevel.Info)
                .ConfigureAwait(false);
            var enabled = await enableModule(module, timeoutSeconds, onOutput, ct).ConfigureAwait(false);
            if (enabled.ExitCode == 0) continue;
            await onOutput(
                $"The Apache module {module} could not be enabled; the configuration set was not applied. Enable it from the server's Apache page or reinstall the agent with --enable-apache-manage.",
                TaskLogLevel.Error).ConfigureAwait(false);
            return enabled;
        }
        return new ExecutorResult(0, false);
    }

    private static bool TryDecodeConfigSet(
        IReadOnlyDictionary<string, string> envVars,
        out Dictionary<string, byte[]> files,
        out string error)
    {
        files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        error = string.Empty;
        if (!envVars.TryGetValue("AETHEUS_APACHE_CONFIG_SET_B64", out var encoded)
            || string.IsNullOrWhiteSpace(encoded))
        {
            error = "Missing AETHEUS_APACHE_CONFIG_SET_B64 environment variable.";
            return false;
        }
        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            var manifest = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (manifest is null || manifest.Count is < 1 or > 32)
            {
                error = "Apache configuration set must contain between 1 and 32 files.";
                return false;
            }
            var total = 0;
            foreach (var (name, content) in manifest)
            {
                if (!OperationTargetValidator.ApacheSiteFileRegex().IsMatch(name))
                {
                    error = $"Invalid Apache destination filename '{name}'.";
                    return false;
                }
                var bytes = Convert.FromBase64String(content);
                total += bytes.Length;
                if (bytes.Length == 0 || total > 1024 * 1024)
                {
                    error = "Apache configuration set is empty or exceeds the 1 Mo safety limit.";
                    return false;
                }
                files[name] = bytes;
            }
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            error = $"Invalid Apache configuration-set payload: {ex.Message}";
            return false;
        }
    }

    private ApacheConfigSnapshot CaptureSnapshot(string name)
    {
        var available = Path.Combine(sitesAvailablePath, name);
        var enabled = Path.Combine(sitesEnabledPath, name);
        byte[]? availableContent = File.Exists(available) ? File.ReadAllBytes(available) : null;
        byte[]? enabledContent = null;
        string? enabledLinkTarget = null;
        if (File.Exists(enabled) || Directory.Exists(enabled))
        {
            enabledLinkTarget = new FileInfo(enabled).LinkTarget;
            if (enabledLinkTarget is null && File.Exists(enabled)) enabledContent = File.ReadAllBytes(enabled);
        }
        return new ApacheConfigSnapshot(availableContent, enabledLinkTarget, enabledContent);
    }

    // Each entry is marked changed only once the call that changes it returned: the temporary file is the agent's own,
    // the rename over the site file is atomic, and a link that could not be removed or created was not changed.
    private async Task WriteAndEnableAsync(string name, byte[] content, ApacheConfigChanges changes, CancellationToken ct)
    {
        var available = Path.Combine(sitesAvailablePath, name);
        var enabled = Path.Combine(sitesEnabledPath, name);
        var temporary = Path.Combine(sitesAvailablePath, $".{name}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, content, ct).ConfigureAwait(false);
            File.Move(temporary, available, overwrite: true);
            changes.Available.Add(name);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        if (File.Exists(enabled) || Directory.Exists(enabled))
        {
            File.Delete(enabled);
            changes.Enabled.Add(name);
        }
        createSiteSymbolicLink(enabled, available);
        changes.Enabled.Add(name);
    }

    private async Task<bool> RestoreAndReloadAsync(
        IReadOnlyDictionary<string, ApacheConfigSnapshot> snapshots,
        ApacheConfigChanges changes,
        int timeoutSeconds,
        Func<string, TaskLogLevel, Task> onOutput)
    {
        // The restore runs on its own bounded budget: the caller's token may already be cancelled,
        // and a restore that stops half-way is as bad as the interrupted apply it compensates.
        using var restoreCts = new CancellationTokenSource(TimeSpan.FromSeconds(2L * timeoutSeconds + 30));
        var ct = restoreCts.Token;
        try
        {
            foreach (var (name, snapshot) in snapshots)
            {
                var availableChanged = changes.Available.Contains(name);
                var enabledChanged = changes.Enabled.Contains(name);
                var available = Path.Combine(sitesAvailablePath, name);
                var enabled = Path.Combine(sitesEnabledPath, name);
                if (enabledChanged && (File.Exists(enabled) || Directory.Exists(enabled))) File.Delete(enabled);
                if (availableChanged)
                {
                    if (File.Exists(available)) File.Delete(available);
                    if (snapshot.AvailableContent is not null)
                        await File.WriteAllBytesAsync(available, snapshot.AvailableContent, ct).ConfigureAwait(false);
                }
                if (!enabledChanged) continue;
                if (snapshot.EnabledLinkTarget is not null)
                    createSiteSymbolicLink(enabled, snapshot.EnabledLinkTarget);
                else if (snapshot.EnabledContent is not null)
                    await File.WriteAllBytesAsync(enabled, snapshot.EnabledContent, ct).ConfigureAwait(false);
            }

            var restoredTest = await runPrivilegedOperation(
                OperationKind.ApacheTestConfig, timeoutSeconds, onOutput, ct).ConfigureAwait(false);
            if (restoredTest.ExitCode != 0)
            {
                await onOutput(
                    "Previous Apache configuration was restored on disk but did not pass configtest; manual intervention is required.",
                    TaskLogLevel.Error).ConfigureAwait(false);
                return false;
            }

            var restoredReload = await runPrivilegedOperation(
                OperationKind.ApacheReload, timeoutSeconds, onOutput, ct).ConfigureAwait(false);
            if (restoredReload.ExitCode == 0) return true;
            await onOutput(
                "Previous Apache configuration passed configtest but could not be reloaded; manual intervention is required.",
                TaskLogLevel.Error).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex)
        {
            await onOutput(
                $"Could not fully restore the previous Apache configuration: {ex.Message}. Manual intervention is required.",
                TaskLogLevel.Error).ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>The site files and sites-enabled entries the apply really replaced or removed, by site file name.</summary>
    private sealed class ApacheConfigChanges
    {
        internal HashSet<string> Available { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> Enabled { get; } = new(StringComparer.Ordinal);
        internal bool IsEmpty => Available.Count == 0 && Enabled.Count == 0;
    }

    private sealed record ApacheConfigSnapshot(
        byte[]? AvailableContent,
        string? EnabledLinkTarget,
        byte[]? EnabledContent);
}
