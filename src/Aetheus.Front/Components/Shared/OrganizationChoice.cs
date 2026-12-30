// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// The organization the whole site is limited to (ORG25-1), as the transport reads it: every API request
/// (<see cref="OrganizationChoiceHandler"/>) and every realtime connection (<see cref="HubConnectionFactory"/>) carries
/// it, and the server narrows its lists to it. Written only by <see cref="ActiveOrganizationService"/>, the one place the
/// user's choice lives; apart from it because the HTTP client that service uses is itself built on this value.
/// </summary>
public sealed class OrganizationChoice
{
    /// <summary>The chosen organization; null for every organization the user may read.</summary>
    public int? OrganizationId { get; private set; }

    /// <summary>Raised after the value changed: what was loaded for the previous one is to be dropped.</summary>
    public event Action? Changed;

    /// <summary>Raised when the server refuses the choice: the user left that organization, or it was deleted.</summary>
    public event Action? Refused;

    internal void Set(int? organizationId)
    {
        if (OrganizationId == organizationId) return;
        OrganizationId = organizationId;
        Changed?.Invoke();
    }

    /// <summary>Reports a refusal of <paramref name="organizationId"/>, ignored when the choice already moved on.</summary>
    internal void ReportRefused(int organizationId)
    {
        if (OrganizationId == organizationId) Refused?.Invoke();
    }
}
