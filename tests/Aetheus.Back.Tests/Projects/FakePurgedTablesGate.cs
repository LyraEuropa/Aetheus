// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Projects;

namespace Aetheus.Back.Tests.Projects;

/// <summary>A gate a test opens or closes; the real one is covered on PostgreSQL.</summary>
internal sealed class FakePurgedTablesGate : IPurgedTablesGate
{
    public bool Rewriting { get; set; }

    public Task<bool> IsRewritingAsync(CancellationToken ct) => Task.FromResult(Rewriting);

    public async Task<bool> TryRunAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        if (Rewriting) return false;
        await work(ct);
        return true;
    }

    public Task HoldAsync(Func<CancellationToken, Task> work, CancellationToken ct) => work(ct);
}
