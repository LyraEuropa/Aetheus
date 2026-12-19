// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Tasks;

public enum ExecutorType
{
    Shell = 0,
    Docker = 1,
    /// <summary>
    /// F-32 / Hardening (#30): typed agent operation (no shell, no allow-list). The associated
    /// task carries an <see cref="OperationKind"/> that selects the executor on the agent side.
    /// </summary>
    Operation = 2,
    /// <summary>
    /// Phase 2 isolation: the step's shell script runs inside an ephemeral, hardened container
    /// (<c>docker run --rm --cap-drop ALL --security-opt no-new-privileges --pids-limit …</c>). The
    /// task carries a container spec (image / runtime / network) and mounts the run workspace at
    /// <c>/w</c>. The agent destroys the container when the step finishes.
    /// </summary>
    Container = 3,
    /// <summary>
    /// PLAN-003 L51: a <c>shell:</c> step of a stage that demands <c>shell.posix</c>, placed on a Windows agent that
    /// reports Git for Windows' bash (<c>AgentCapabilities.PosixShell</c>). <see cref="PendingTaskDto.Command"/> is the
    /// POSIX script the Linux agent would run under <c>/bin/bash</c>; the Windows agent runs it under that bash instead of
    /// PowerShell. Never sent to a Linux agent, whose <see cref="Shell"/> executor is already POSIX.
    /// </summary>
    PosixShell = 4
}
