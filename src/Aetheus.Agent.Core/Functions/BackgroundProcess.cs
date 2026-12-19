// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;

namespace Aetheus.Agent.Core.Functions;

/// <summary>A process a function leaves running while it works (the script's <c>cmd &gt; log 2&gt;&amp;1
/// &amp;</c>), stopped and awaited when disposed (the script's <c>kill; wait</c>).</summary>
internal interface IBackgroundProcess : IAsyncDisposable;

/// <summary>Starts a background process whose standard output and error are appended to a log
/// file.</summary>
internal delegate IBackgroundProcess BackgroundProcessLauncher(ProcessStartInfo startInfo, string logFile);

/// <inheritdoc cref="IBackgroundProcess"/>
internal sealed class BackgroundProcess : IBackgroundProcess
{
    private readonly Process _process;
    private readonly StreamWriter _log;

    private BackgroundProcess(Process process, StreamWriter log)
    {
        _process = process;
        _log = log;
    }

    /// <summary>The launcher outside tests.</summary>
    public static IBackgroundProcess Start(ProcessStartInfo startInfo, string logFile)
    {
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.UseShellExecute = false;
        var log = new StreamWriter(logFile, append: true) { AutoFlush = true };
        var process = new Process { StartInfo = startInfo };
        DataReceivedEventHandler append = (_, line) =>
        {
            if (line.Data is null)
                return;
            lock (log)
                log.WriteLine(line.Data);
        };
        process.OutputDataReceived += append;
        process.ErrorDataReceived += append;
        try
        {
            process.Start();
        }
        catch
        {
            process.Dispose();
            log.Dispose();
            throw;
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new BackgroundProcess(process, log);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // The process was started by Start, so Kill is a no-op once it has exited: no race to catch.
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is AggregateException or System.ComponentModel.Win32Exception)
            {
                // A tree it could not kill whole is said in the process log the function shows, and the process
                // itself is killed so the wait below ends.
                lock (_log)
                    _log.WriteLine($"[aetheus] could not kill the whole process tree of PID {_process.Id} ({ex.Message}); killing the process itself");
                _process.Kill(entireProcessTree: false);
            }
            await _process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _process.Dispose();
            lock (_log)
                _log.Dispose();
        }
    }
}
