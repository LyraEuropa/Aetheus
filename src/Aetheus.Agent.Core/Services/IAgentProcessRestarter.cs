// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Services;

public interface IAgentProcessRestarter
{
    void Restart(string reason);

    /// <summary>
    /// Ends the agent after a successful self-update hand-off. On Windows the detached update helper stops
    /// the service through the service manager (a clean stop, so no recovery restart races the file copy)
    /// and starts it again itself; the process only ends with an error exit when no such stop came.
    /// Elsewhere the process ends at once and the service manager starts it again.
    /// </summary>
    Task RestartAfterSelfUpdateAsync(string reason);
}
