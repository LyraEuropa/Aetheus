// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>The resource whose rights and organization an object follows: itself, or the project, server or pipeline it hangs from.</summary>
public sealed record OwnedResource(ResourceType Type, int Id);
