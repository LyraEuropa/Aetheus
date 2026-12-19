// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// Runs before the automatic 400 of <c>[ApiController]</c> (<c>ModelStateInvalidFilter</c>, order -2000): when the
/// bound heartbeat failed validation, its overlong inventory strings are fitted to their limit
/// (<see cref="HeartbeatInventoryStringFitter"/>) and the heartbeat is validated again. Any other invalid field
/// (a range, a list over its item count, a malformed body, an overlong identity field) still refuses the request.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class FitHeartbeatInventoryAttribute : ActionFilterAttribute
{
    public FitHeartbeatInventoryAttribute() => Order = int.MinValue;

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (context.ModelState.IsValid) return;
        // A body that did not bind (malformed JSON, wrong type) is refused as before.
        if (context.ModelState.Values.Any(entry => entry.Errors.Any(error => error.Exception is not null))) return;
        if (context.ActionArguments.Values.OfType<ServerHeartbeatDto>().FirstOrDefault() is not { } heartbeat) return;

        var trimmed = HeartbeatInventoryStringFitter.FitInventory(heartbeat);
        if (trimmed.Count == 0) return;

        context.ModelState.Clear();
        var services = context.HttpContext.RequestServices;
        services.GetRequiredService<IObjectModelValidator>()
            .Validate(context, validationState: null, prefix: string.Empty, model: heartbeat);

        // Debug, not Warning: an agent that keeps sending the value would write this line every heartbeat. The
        // trimmed value itself ends with the marker, which the UI shows. Field paths only, never the values.
        services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(HeartbeatInventoryStringFitter))
            .LogDebug("Heartbeat for server {ServerId}: {Count} inventory value(s) over their length limit trimmed ({Fields})",
                context.RouteData.Values["id"], trimmed.Count, string.Join(", ", trimmed.Take(5)));
    }
}
