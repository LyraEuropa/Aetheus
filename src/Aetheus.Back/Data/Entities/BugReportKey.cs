// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Data.Entities;

/// <summary>
/// An ingestion key of a project's bug inbox: the credential an application of the project sends in the
/// <c>X-Bug-Report-Key</c> header of <c>POST /api/bug-reports</c>. The key identifies the project, never a user.
/// Like a <see cref="PersonalAccessToken"/>, only a keyed HMAC-SHA256 hash is stored; the plaintext is shown once
/// at creation. A revoked key is inert at once.
/// </summary>
public class BugReportKey
{
    public int Id { get; set; }

    public int ProjectId { get; set; }

    /// <summary>Label chosen by the administrator to tell keys apart (the application that holds it).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>HMAC-SHA256 of the plaintext under the bug report key purpose, never the plaintext.</summary>
    public string KeyHash { get; set; } = string.Empty;

    /// <summary>Short non-secret leading fragment of the plaintext, for display.</summary>
    public string KeyPrefix { get; set; } = string.Empty;

    /// <summary>User name of the administrator who generated the key.</summary>
    public string CreatedBy { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }

    /// <summary>Last accepted request, written at most once a minute.</summary>
    public DateTime? LastUsedAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    public Project Project { get; set; } = null!;

    public bool IsRevoked => RevokedAt is not null;
}
