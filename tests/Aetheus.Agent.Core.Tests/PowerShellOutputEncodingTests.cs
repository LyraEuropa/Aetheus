// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Text;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Services;
using Aetheus.Agent.Windows.Executors;
using Aetheus.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Agent.Core.Tests;

/// <summary>O-16: the French output of dotnet reached a Windows step log as mojibake ("La gÃ©nÃ©ration a rÃ©ussi").
/// The agent runs as a service without a console, so the step's redirected streams were decoded with the ANSI code
/// page (1252) while the tools write UTF-8, and PowerShell wrote its own text in the console code page.</summary>
[Collection(ProcessSpawningTestCollection.Name)]
public sealed class PowerShellOutputEncodingTests
{
    private const string NativeLine = "La génération a réussi";
    private const string NativeSummary = "Réussi!  - échec : 0";

    [PlatformFact("windows")]
    public async Task Step_NativeUtf8OutputAndPowerShellText_ArriveWithTheirAccents()
    {
        var file = Path.Combine(Path.GetTempPath(), $"aetheus-o16-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(
            file,
            NativeLine + "\r\n" + NativeSummary + "\r\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            TestContext.Current.CancellationToken);
        try
        {
            var command = "Write-Output 'Déjà compilé'; [Console]::Error.WriteLine('Échec à l''étape'); "
                + $"cmd /c type \"{file}\"; cmd /c type \"{file}\" | ForEach-Object {{ $_ }}";
            var lines = new ConcurrentQueue<(string Line, TaskLogLevel Level)>();
            var runner = new ExecutorProcessRunner(
                new AgentRuntimeHealth(TimeProvider.System), NullLogger<ExecutorProcessRunner>.Instance);

            var result = await runner.RunAsync(
                PowerShellSelection.StartInfo(PowerShellSelection.WindowsPowerShell, command),
                timeoutSeconds: 60,
                (line, level) =>
                {
                    lines.Enqueue((line, level));
                    return Task.CompletedTask;
                },
                TestContext.Current.CancellationToken);

            Assert.Equal(0, result.ExitCode);
            var output = lines.Select(static entry => entry.Line).ToList();
            Assert.Contains("Déjà compilé", output);
            Assert.Contains(output, static line => line.EndsWith("Échec à l'étape", StringComparison.Ordinal));
            // Once straight to the stream, once through a PowerShell pipeline that decodes the native output.
            Assert.Equal(2, output.Count(static line => line == NativeLine));
            Assert.Equal(2, output.Count(static line => line == NativeSummary));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
