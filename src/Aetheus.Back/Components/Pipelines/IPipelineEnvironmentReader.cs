// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// The environment a stage names, as the run's project sees it, and the checks it carries. The port of
/// the environment lock gate and the environment-check guard (audit AUD-07).
/// <see cref="IPipelineRepository"/> composes it and delegates to the same queries.
/// </summary>
public interface IPipelineEnvironmentReader
{
    /// <summary>BACK-018: the environment called <paramref name="name"/> as a run of
    /// <paramref name="projectId"/> sees it: the project's own first, then a shared one (no project),
    /// never one of another project. Loaded with its servers and checks.</summary>
    Task<Data.Entities.Environment?> FindEnvironmentByNameAsync(string name, int? projectId, CancellationToken ct = default);

    /// <summary>The project's own environments called <c>prod</c> or <c>production</c>, whatever the case; a shared
    /// environment of that name is not the project's production.</summary>
    Task<List<Data.Entities.Environment>> FindProductionEnvironmentsAsync(int projectId, CancellationToken ct = default);

    Task<List<EnvironmentCheck>> GetEnvironmentChecksAsync(int environmentId, CancellationToken ct = default);

    /// <summary>The production server the setup wizard recorded for <paramref name="projectId"/>: the entry
    /// <see cref="PipelineProductionServerDefault.LibraryEntryKey"/> of the project's own library <c>&lt;slug&gt;.prod</c>,
    /// trimmed; null when the project, the library or the entry is missing or the entry is empty. Kept in Aetheus, never in
    /// the project's repository, so no host name is committed to an application's source.</summary>
    Task<string?> FindRecordedProductionServerAsync(int projectId, CancellationToken ct = default);
}
