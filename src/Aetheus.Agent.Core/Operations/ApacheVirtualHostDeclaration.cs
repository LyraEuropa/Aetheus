// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Operations;

/// <summary>One host name a virtual host answers on one port (<see cref="AnyPort"/> for an address without one).</summary>
internal readonly record struct ApacheVirtualHostDeclaration(string Port, string Name)
{
    internal const string AnyPort = "*";

    /// <summary>The same name on the same port, a wildcard port matching every port.</summary>
    internal bool Overlaps(ApacheVirtualHostDeclaration other) =>
        string.Equals(Name, other.Name, StringComparison.Ordinal)
        && (Port == AnyPort || other.Port == AnyPort || string.Equals(Port, other.Port, StringComparison.Ordinal));
}
