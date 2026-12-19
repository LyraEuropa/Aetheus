// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// JS interop made while a component is disposed. The browser runtime may already be gone
/// (<see cref="JSDisconnectedException"/>) or the call cancelled with it; both are ordinary teardown and
/// leave a Debug line. Any other failure of the JS side propagates.
/// </summary>
public static class JsRuntimeTeardownExtensions
{
    /// <summary>Releases JS-side state of a component being disposed.</summary>
    /// <param name="js">The runtime.</param>
    /// <param name="logger">Where the skipped call is logged (Debug).</param>
    /// <param name="elementMayBeGone">
    /// True when the JS side throws for an element that unmounted before the release ran: that
    /// <see cref="JSException"/> is then ordinary teardown too.
    /// </param>
    /// <param name="identifier">The JS function.</param>
    /// <param name="args">Its arguments.</param>
    public static async ValueTask InvokeVoidOnTeardownAsync(
        this IJSRuntime js, ILogger logger, bool elementMayBeGone, string identifier, params object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(js);
        try
        {
            await js.InvokeVoidAsync(identifier, args);
        }
        catch (Exception exception) when (exception is JSDisconnectedException or OperationCanceledException
            || (elementMayBeGone && exception is JSException))
        {
            logger.LogJsSkipped(exception, identifier);
        }
    }
}
