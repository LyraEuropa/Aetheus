// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Agent.Core.Collectors;

/// <summary>Reads the fields of a <c>docker inspect</c> answer. A type of its own so that the classes that read that
/// answer do not depend on one another for it.</summary>
internal static class DockerInspectJson
{
    /// <summary>The string under <paramref name="property"/>; empty when it is absent or not a string.</summary>
    internal static string String(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
