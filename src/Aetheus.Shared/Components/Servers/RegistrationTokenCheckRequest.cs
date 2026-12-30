// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Servers;

/// <summary>What an installer asks before it touches the agent already there: would this token install this machine?</summary>
public sealed record RegistrationTokenCheckRequest
{
    [Required]
    [StringLength(500)]
    public string RegistrationToken { get; init; } = string.Empty;

    /// <summary>The name the agent will enroll with. Left out when the installer cannot tell the machine identity:
    /// only the token is checked then.</summary>
    [StringLength(200)]
    public string? Hostname { get; init; }

    /// <summary>The same application-keyed fingerprint as <see cref="ServerRegistrationRequest.MachineIdHash"/>.</summary>
    [StringLength(64)]
    public string? MachineIdHash { get; init; }
}
