// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;

namespace Aetheus.Agent.Windows.Executors;

/// <summary>What one probe of PowerShell 7 (<c>pwsh</c>) found.</summary>
internal enum PowerShellProbeResult
{
    /// <summary>pwsh started and exited cleanly.</summary>
    Available,

    /// <summary>pwsh is not installed or cannot run: a definitive answer.</summary>
    Unavailable,

    /// <summary>pwsh did not answer within the probe timeout: nothing is known yet.</summary>
    TimedOut
}

/// <summary>The shell a step runs under; <see cref="ReportFallback"/> is true for the first fallback only, so the
/// executor logs it once.</summary>
internal readonly record struct PowerShellChoice(string Shell, PowerShellProbeResult Probe, bool ReportFallback);

/// <summary>Platform-independent choice between PowerShell 7 and Windows PowerShell 5.1 (W-2). Only a definitive
/// probe answer is kept for the life of the agent: a timed-out probe runs the step under Windows PowerShell and
/// probes again on the next step, so one slow pwsh start no longer pins 5.1 until the agent restarts.</summary>
internal sealed class PowerShellSelection(Func<PowerShellProbeResult> probePwsh)
{
    public const string PowerShell7 = "pwsh";
    public const string WindowsPowerShell = "powershell";

    private readonly Lock _sync = new();
    private PowerShellChoice? _settled;
    private bool _fallbackReported;

    public PowerShellChoice Resolve()
    {
        lock (_sync)
        {
            if (_settled is { } settled)
                return settled with { ReportFallback = false };

            var probe = probePwsh();
            if (probe == PowerShellProbeResult.Available)
            {
                _settled = new PowerShellChoice(PowerShell7, probe, ReportFallback: false);
                return _settled.Value;
            }

            var choice = new PowerShellChoice(WindowsPowerShell, probe, ReportFallback: !_fallbackReported);
            _fallbackReported = true;
            if (probe == PowerShellProbeResult.Unavailable)
                _settled = choice;
            return choice;
        }
    }

    /// <summary>Run before every step (O-16): PowerShell writes its own text, and decodes the output of the native
    /// commands it pipes, in UTF-8 instead of the console code page (850 or 1252 on a French host).</summary>
    public const string Utf8Prelude =
        "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); $OutputEncoding = [Console]::OutputEncoding\n";

    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The arguments of a step: no logo, no prompt, and no machine or account profile, so a step behaves
    /// the same on every host (W-3); the command runs after <see cref="Utf8Prelude"/>.</summary>
    public static IReadOnlyList<string> CommandArguments(string command) =>
        ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", Utf8Prelude + command];

    /// <summary>How a step's shell is started, its output and error streams redirected to the agent and read as
    /// UTF-8 (O-16): the agent runs as a service without a console, so .NET would otherwise decode them with the ANSI
    /// code page (1252) and dotnet's French output would arrive as "La gÃ©nÃ©ration a rÃ©ussi".</summary>
    public static ProcessStartInfo StartInfo(string shell, string command)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = shell,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8WithoutBom,
            StandardErrorEncoding = Utf8WithoutBom,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in CommandArguments(command))
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }
}
