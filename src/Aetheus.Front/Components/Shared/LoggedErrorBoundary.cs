// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging;

namespace Aetheus.Front.Components.Shared;

public sealed class LoggedErrorBoundary : ErrorBoundary
{
    [Inject] private ClientErrorReporter Reporter { get; set; } = default!;
    [Inject] private ILogger<LoggedErrorBoundary> Logger { get; set; } = default!;

    public string? CorrelationId { get; private set; }

    protected override Task OnErrorAsync(Exception exception)
    {
        CorrelationId = Guid.NewGuid().ToString("N");
        // Also write the exception to the browser console: the error card only says "An error occurred",
        // and the console is what an E2E run collects, even when the report below never reaches the server.
        Logger.LogError(exception, "Unhandled client exception caught by the error boundary (correlation {CorrelationId})", CorrelationId);
        // Include the call stack so a reported exception identifies the failing screen and call
        // path.
        Reporter.Report(
            CorrelationId,
            $"Unhandled client exception: {exception.GetType().Name}",
            exception.Message,
            exception.StackTrace);
        return Task.CompletedTask;
    }

    public new void Recover()
    {
        CorrelationId = null;
        base.Recover();
    }
}
