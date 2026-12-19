// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Tasks;

public enum TaskExecutionStatus
{
    Pending = 0,
    Assigned = 1,
    Running = 2,
    Success = 3,
    Failed = 4,
    Timeout = 5,
    Cancelled = 6,

    /// <summary>A pipeline step the engine did not run because its own condition, or its stage's, evaluated false.
    /// Terminal, neither a failure nor a cancellation: the run goes on past it. Only pipeline step runs carry it;
    /// an agent task never does. Rows written before it existed are Cancelled with a SkippedCondition, and the
    /// run mappers read them as Skipped.</summary>
    Skipped = 7
}
