// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Projects;

/// <summary>What the last reading of nuget.org said of a project's published package.</summary>
public enum NuGetVersionState
{
    /// <summary>nuget.org has not been read for this package yet.</summary>
    NotChecked = 0,

    /// <summary>The latest stable version was read.</summary>
    Published = 1,

    /// <summary>nuget.org answered that it lists no stable version of the package.</summary>
    NotPublished = 2,

    /// <summary>The last reading got no usable answer; a version read before is kept with its date.</summary>
    Unreachable = 3
}
