// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Git;

/// <summary>
/// One operation at a time on the external mirror of a project, across the instances of the backend: a refresh, a change of
/// address, the first clone and a detach all write the same directory and the same rows.
/// </summary>
public interface IExternalMirrorGate
{
    /// <summary>Runs <paramref name="operation"/> once no other one holds the project's mirror. What was read before the wait may
    /// be out of date by then: the operation reads its rows itself.</summary>
    /// <exception cref="ConflictException">The operation that holds the mirror did not end in time; nothing ran.</exception>
    Task<T> RunAsync<T>(int projectId, Func<CancellationToken, Task<T>> operation, CancellationToken ct = default);
}
