// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.VariableLibraries;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// The network-mode variables of the Compose file's host-network services (<c>network_mode: ${NAME:-host}</c>, 2026-11-22). The
/// QA stack runs beside production on the same server, so the QA library is given <c>bridge</c> and the two never fight for the
/// same host ports. In production the choice is the operator's: the value typed is written, none keeps the host network the
/// file defaults to. An entry a library already holds with a value is never overwritten.
/// </summary>
internal static class ProductionHostNetworkSetup
{
    private const string QaSuffix = ".qa";
    private const int ResourceSearchPageSize = 50;

    /// <summary>The variables the setup may write: those of a host-network service that the analysis left to their default
    /// (a variable the file also requires is asked like any other).</summary>
    public static List<string> Variables(PipelineProductionAnalysisDto analysis, IEnumerable<ProductionVariablePlan> plans)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        var optional = plans.Where(plan => plan.Kind == ProductionVariableKind.Optional)
            .Select(plan => plan.Name).ToHashSet(StringComparer.Ordinal);
        return [.. analysis.HostNetworkServices
            .Select(service => service.Variable)
            .OfType<string>()
            .Where(optional.Contains)
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The production value of <paramref name="name"/>: the one typed, when the library does not hold one yet.
    /// Returns what to write (null for nothing), with the id of the empty entry to fill when there is one.</summary>
    public static (string Value, int? EmptyEntryId)? ProductionWrite(
        string name, IReadOnlyDictionary<string, string> values, IReadOnlyDictionary<string, VariableEntryDto> held)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(held);
        if (!values.TryGetValue(name, out var given) || string.IsNullOrWhiteSpace(given)) return null;
        var key = AgentEnvironmentPolicy.StepSafeName(name);
        if (!held.TryGetValue(key, out var entry)) return (given.Trim(), null);
        return entry.Value.Length == 0 ? (given.Trim(), entry.Id) : null;
    }

    /// <summary>Gives each variable <see cref="ComposeHostNetworkReader.IsolatedMode"/> in the project's QA library, when the
    /// project has one; a key it already holds is kept as it is.</summary>
    public static async Task<List<ProductionAppliedEntryDto>> ApplyQaAsync(
        IVariableLibraryService libraries, int projectId, string slug, IReadOnlyList<string> variables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(libraries);
        if (variables.Count == 0) return [];
        var name = slug + QaSuffix;
        var library = (await libraries.GetLibrariesAsync(
                projectId, request: new PaginationRequest { Page = 1, PageSize = ResourceSearchPageSize, Search = name }, ct: ct)
                .ConfigureAwait(false)).Items
            .FirstOrDefault(item => item.ProjectId == projectId && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (library is null) return [];

        var held = (await libraries.ExportEntriesAsync(library.Id, ct).ConfigureAwait(false))
            .Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        var entries = new List<ProductionAppliedEntryDto>();
        var adds = new List<CreateVariableEntryRequest>();
        foreach (var key in variables.Select(AgentEnvironmentPolicy.StepSafeName))
        {
            var kept = held.Contains(key);
            if (!kept) adds.Add(new CreateVariableEntryRequest { Key = key, Value = ComposeHostNetworkReader.IsolatedMode });
            entries.Add(new ProductionAppliedEntryDto
            {
                Name = key,
                Secret = false,
                Outcome = kept ? ProductionEntryOutcome.Kept : ProductionEntryOutcome.Created
            });
        }
        if (adds.Count > 0)
            await libraries.ImportEntriesAsync(library.Id, adds, ct).ConfigureAwait(false);
        return entries;
    }
}
