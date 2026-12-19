// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json.Serialization;

namespace Aetheus.Agent.Core.Collectors;

/// <summary>One entry of `docker compose ls -a --format json`.</summary>
internal sealed record DockerComposeLsEntry(string? Name, string? Status, string? ConfigFiles);

[JsonSerializable(typeof(List<DockerComposeLsEntry>))]
internal sealed partial class DockerComposeLsJsonContext : JsonSerializerContext;
