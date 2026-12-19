// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Data.Entities;

public class BranchProtectionRule
{
    public int Id { get; set; }
    public int GitInternalRepoId { get; set; }
    public string Pattern { get; set; } = string.Empty;
    public bool PreventDeletion { get; set; } = true;
    public bool PreventForcePush { get; set; } = true;

    /// <summary>Decision D13 (BACK-013): who may move a matching branch. It replaced the former
    /// RequirePullRequest column, which stays in the database until its contract step
    /// (<c>SchemaContractionRegistry</c>) and is no longer mapped.</summary>
    public BranchProtectionLevel ProtectionLevel { get; set; }

    public DateTime CreatedAt { get; set; }

    // Navigation
    public GitInternalRepo Repo { get; set; } = null!;
}
