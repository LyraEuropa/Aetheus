// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Projects;

/// <summary>Recette R-74: bounds of what a background project deletion stores.</summary>
public static class ProjectDeletionLimits
{
    /// <summary>The longest failure reason kept on the project (<c>ProjectDto.DeletionFailure</c>).</summary>
    public const int FailureMaxLength = 1000;
}
