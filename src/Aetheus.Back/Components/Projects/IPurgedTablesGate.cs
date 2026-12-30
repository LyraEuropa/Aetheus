// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>
/// « Libérer la place » holds the table it rewrites locked for minutes: a query on it waits, then fails. Whatever
/// reads or deletes in the purged tables on its own asks here first, on both blue-green colours.
/// </summary>
public interface IPurgedTablesGate
{
    /// <summary>Whether a request of the queue is running.</summary>
    Task<bool> IsRewritingAsync(CancellationToken ct);

    /// <summary>Runs <paramref name="work"/> while no rewrite runs, none starting before it ends. False, the work
    /// not run, when one is running.</summary>
    Task<bool> TryRunAsync(Func<CancellationToken, Task> work, CancellationToken ct);

    /// <summary>Runs <paramref name="work"/> once no other holder works on the tables: the runner marks its request
    /// running here.</summary>
    Task HoldAsync(Func<CancellationToken, Task> work, CancellationToken ct);
}
