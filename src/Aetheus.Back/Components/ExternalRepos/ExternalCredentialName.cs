// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.ServiceConnections;

namespace Aetheus.Back.Components.ExternalRepos;

/// <summary>The name of the service connection that holds the credential of an external repository.</summary>
internal static class ExternalCredentialName
{
    /// <summary>The length of <c>ServiceConnection.Name</c>.</summary>
    internal const int MaxLength = 100;

    /// <summary>The name for that repository, once it is known to be storable: names are unique across the installation.</summary>
    public static async Task<string> ReserveAsync(
        IServiceConnectionRepository connections, string ownerOrGroup, string repositoryName, string? current, CancellationToken ct)
    {
        var name = $"git-{ownerOrGroup}-{repositoryName}";
        if (name == current) return name;
        if (name.Length > MaxLength)
            throw new BadRequestException(
                $"The credential of this repository would be stored as '{name}', which is over {MaxLength} characters: "
                + "the owner and the repository name are too long together. Nothing changed.");
        return await connections.NameExistsAsync(name, ct).ConfigureAwait(false) ? throw Taken(name) : name;
    }

    public static ConflictException Taken(string name) => new(
        $"A service connection named '{name}' already exists, and this repository's credential needs that name. "
        + "Rename or delete it first. Nothing changed.");
}
