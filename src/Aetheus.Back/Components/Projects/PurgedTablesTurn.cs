// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>One holder per backend waits for the database lock of <see cref="PurgedTablesGate"/>; the others wait
/// here, where no database command timeout applies to them.</summary>
public sealed class PurgedTablesTurn : IDisposable
{
    private readonly SemaphoreSlim _turn = new(1, 1);

    public Task WaitAsync(CancellationToken ct) => _turn.WaitAsync(ct);

    public void Release() => _turn.Release();

    public void Dispose() => _turn.Dispose();
}
