// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Pipelines;

/// <summary>What the branch files and the fleet say about the templates' default commands (R-10 to R-13), read once per
/// project and branch when the Capabilities step opens. <see cref="Value"/> is null while unknown: nothing is read, so nothing
/// is claimed.</summary>
internal sealed class PipelineSetupDetectionReader(ApiClient api)
{
    private int? _projectId;
    private string? _requestedBranch;

    /// <summary>What the repository holds; null while unknown.</summary>
    public PipelineSetupDetectionDto? Value { get; private set; }

    /// <summary>The branch that was read; null while unknown.</summary>
    public string? Branch { get; private set; }

    /// <summary>Forgets the reading, so the next <see cref="ReadAsync"/> reads again (another project, a mirror just synchronized).</summary>
    public void Forget()
    {
        Value = null;
        Branch = null;
        _projectId = null;
        _requestedBranch = null;
    }

    /// <summary>Reads the project's branch once; a project already read on that branch is not read again, and a failed read leaves
    /// nothing claimed. <paramref name="branch"/> is the branch the pipelines will read (chosen on the wizard's first step): a
    /// warning must name that branch, not the repository's default one. A branch picked after a first reading is read in its turn.</summary>
    public async Task ReadAsync(int projectId, string? branch = null)
    {
        if (_projectId == projectId && _requestedBranch == branch) return;
        _projectId = projectId;
        _requestedBranch = branch;
        try
        {
            var verdict = await api.Pipelines.CheckSetupReadinessAsync(projectId, PipelineSetupDetectionText.DetectedTemplates, branch);
            Value = verdict?.Detection;
            Branch = verdict?.InspectedBranch;
        }
        catch (HttpRequestException)
        {
            // Nothing is read, so nothing is claimed: no warning, and the starting options stay.
            Forget();
        }
    }
}
