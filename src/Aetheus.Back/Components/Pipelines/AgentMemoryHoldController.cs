// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>An agent reports that it keeps its queued work waiting for memory, or that the wait is over.</summary>
[ApiController]
[Route("api/tasks/memory-hold")]
[Authorize]
public class AgentMemoryHoldController(AgentMemoryHoldService memoryHold) : ControllerBase
{
    [HttpPost]
    [Authorize(Policy = "AgentToken")]
    public async Task<IActionResult> Report(
        [FromQuery] int serverId,
        [FromBody] AgentMemoryHoldRequest hold,
        CancellationToken ct)
    {
        var claim = User.FindFirst("ServerId")?.Value;
        if (claim is null || !int.TryParse(claim, out var agentServerId) || agentServerId != serverId)
            return Forbid();

        await memoryHold.ApplyAsync(serverId, hold, ct);
        return Ok();
    }
}
