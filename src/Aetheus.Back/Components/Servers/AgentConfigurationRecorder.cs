// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// Keeps the agent configuration of the last heartbeat that carried one on the server row, and reads it back
/// for the server page. A heartbeat without it (an agent predating the field) leaves the stored value; the row is
/// written only when the configuration changed.
/// </summary>
internal static class AgentConfigurationRecorder
{
    public static void Apply(Server server, AgentConfigurationDto? configuration)
    {
        if (configuration is null)
            return;
        var json = JsonSerializer.Serialize(configuration);
        if (!string.Equals(server.AgentConfigurationJson, json, StringComparison.Ordinal))
            server.AgentConfigurationJson = json;
    }

    /// <summary>The stored configuration; null when none was reported or the stored value no longer reads
    /// (a configuration blob must never break the server page).</summary>
    public static AgentConfigurationDto? Read(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<AgentConfigurationDto>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
