// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Inventory;
using Aetheus.Shared.Components.VulnerabilityWatch;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>
/// R14-2: whether a NuGet audit warning only states a version the integration branch no longer builds, so that telling the project to fix
/// it by hand would be a false alarm (a QA run of the released version, V-1 rebuilt from main, while develop already pins a fixed version).
/// Fail-safe: every doubt keeps the notice. It is proved only when all of these hold:
/// <list type="bullet">
/// <item>the project names its integration branch (<see cref="DependencyUpdateAuditRun.IntegrationBranch"/>) and the run built another named
/// branch: a run of the integration branch states what is really built there, whatever the inventory holds;</item>
/// <item>the advisory, as the watch holds it, states the reported version affected;</item>
/// <item>every repository inventory of the run's repository was read on that integration branch (an inventory of the repository's default
/// branch main is the published version, not the integration branch), knows something, and has no gap of .NET at all: every project has
/// its own <c>packages.lock.json</c> (no <c>no-lock-file</c>), every MSBuild file is read and imports only files of the repository, every
/// package is named by a single NuGet id; a gap of no technology (a limit, a cut reason) refuses too. A run that names no repository is
/// judged only for a project with a single repository inventory;</item>
/// <item>each version of the package these inventories hold comes from a lock file, and every one of them is outside all the affected
/// ranges of the advisory. Decision 2026-12-14: only lock files prove; a central transitive pin, a project file or any other file states
/// what it names, never what is restored. Residual risk, accepted: a lock file present but stale (restored without
/// <c>RestoreLockedMode</c>);</item>
/// <item>each inventory is the one of the integration branch as it is now (<see cref="IsCurrent"/>, checked by the trigger against the
/// repository): one read before the last push may miss a version that push brought back.</item>
/// </list>
/// </summary>
internal static class NuGetAuditIntegrationFix
{
    private const string Ecosystem = "NuGet";
    private const string Dotnet = "dotnet";
    private const string LockPrefix = "packages.";
    private const string LockSuffix = ".lock.json";
    private const string HeadsPrefix = "refs/heads/";

    public static bool Proves(
        DependencyUpdateAuditRun run, DependencyUpdateAuditAdvisory advisory, string reported, IReadOnlyList<DependencyUpdateIntegrationInventory> inventories)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(advisory);
        ArgumentNullException.ThrowIfNull(inventories);
        if (IntegrationBranchOffTheRun(run) is not { } integration || !advisory.Affects(Ecosystem, reported)) return false;
        // A run that names no repository may have built any of the project's repositories: only a single one says which.
        if (inventories.Count == 0 || (run.SourceRepositoryId is null && inventories.Count > 1)) return false;
        if (!inventories.All(inventory => Covers(inventory, integration))) return false;
        var held = inventories.SelectMany(inventory => inventory.Items).ToList();
        return held.Count > 0 && held.TrueForAll(item => IsLockFile(item.SourcePath) && advisory.Excludes(Ecosystem, item.Version));
    }

    /// <summary>The project's integration branch when the run built another named branch; null when either is not known or they are the same.</summary>
    internal static string? IntegrationBranchOffTheRun(DependencyUpdateAuditRun run)
    {
        var integration = Branch(run.IntegrationBranch);
        var built = Branch(run.BranchName);
        return integration is null || built is null || string.Equals(integration, built, StringComparison.Ordinal) ? null : integration;
    }

    /// <summary>Whether the inventory was read at <paramref name="head"/>, the commit the integration branch of its repository points to
    /// now. An unknown repository, commit or head is not current.</summary>
    internal static bool IsCurrent(DependencyUpdateIntegrationInventory inventory, string? head) =>
        inventory.RepositoryId is not null && !string.IsNullOrEmpty(inventory.CommitSha) && !string.IsNullOrEmpty(head)
        && string.Equals(inventory.CommitSha, head, StringComparison.OrdinalIgnoreCase);

    internal static string IntegrationRevision(string integration) => HeadsPrefix + integration;

    private static string? Branch(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = name.Trim();
        return trimmed.StartsWith(HeadsPrefix, StringComparison.Ordinal) ? trimmed[HeadsPrefix.Length..] : trimmed;
    }

    /// <summary>Read on the integration branch, knowing something, and with no gap that may hide a NuGet version: only the gaps of another
    /// technology are let through. A reason cut to fit its column ends with <see cref="InventoryGapCodes.ReasonTruncated"/>, a gap of no
    /// technology, so a cut .NET gap is never read as absent.</summary>
    private static bool Covers(DependencyUpdateIntegrationInventory inventory, string integration) =>
        inventory.Coverage != ProjectInventoryCoverage.None
        && string.Equals(Branch(inventory.Ref), integration, StringComparison.Ordinal)
        && Gaps(inventory).All(gap => gap.Technology is { } technology && !string.Equals(technology, Dotnet, StringComparison.Ordinal));

    /// <summary>A NuGet lock file (<c>packages.lock.json</c>, <c>packages.&lt;project&gt;.lock.json</c>): what NuGet restored for its project.
    /// Whether a project really uses it is the inventory's call: one no project uses is a gap of .NET
    /// (<see cref="InventoryGapCodes.LockFileNotUsed"/>), which refuses the proof.</summary>
    private static bool IsLockFile(string? path) =>
        path?[(path.LastIndexOf('/') + 1)..] is { } name
        && name.StartsWith(LockPrefix, StringComparison.Ordinal) && name.EndsWith(LockSuffix, StringComparison.Ordinal)
        && name.Length >= LockPrefix.Length + LockSuffix.Length - 1;

    /// <summary>The gaps of the stored reason (<c>code:technology=count, ...</c>, see <c>InventoryBuilder</c>).</summary>
    private static IEnumerable<(string Code, string? Technology)> Gaps(DependencyUpdateIntegrationInventory inventory) =>
        (inventory.Reason ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(part => part.Split('=')[0])
        .Select(key => key.Split(':', 2) is [var code, var technology] ? (code, (string?)technology) : (key, null));
}
