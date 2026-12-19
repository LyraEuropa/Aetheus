// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Mail;

// --- Aggregate heartbeat data ---

public sealed record MailDataDto
{
    public bool IsInstalled { get; init; }
    public bool IsPostfixRunning { get; init; }
    public bool IsDovecotRunning { get; init; }
    [StringLength(100)]
    public string PostfixVersion { get; init; } = string.Empty;
    [StringLength(100)]
    public string DovecotVersion { get; init; } = string.Empty;
    public int QueueSize { get; init; }
    [MaxLength(MailInventoryLimits.MaxDomains)]
    public List<MailDomainDto> Domains { get; init; } = [];
    [MaxLength(MailInventoryLimits.MaxAccounts)]
    public List<MailAccountDto> Accounts { get; init; } = [];

    // Inventory of an existing or adopted mail configuration.
    [StringLength(253)]
    public string Hostname { get; init; } = string.Empty;
    public bool IsOpenDkimRunning { get; init; }
    /// <summary>True when <c>/etc/aetheus/mail-stack.managed</c> exists (stack provisioned by Aetheus).</summary>
    public bool IsManagedByAetheus { get; init; }
    /// <summary>Reported root-owned mail-manage helper version; zero means absent or not
    /// versioned.</summary>
    public int HelperVersion { get; init; }
    /// <summary>The inventory flags are true only when the source was fully read. The backend never
    /// deactivates records from a list whose source could not be read.</summary>
    public bool DomainsCollected { get; init; }
    public bool AccountsCollected { get; init; }
    public bool AliasesCollected { get; init; }
    [MaxLength(MailInventoryLimits.MaxAliases)]
    public List<MailAliasDto> Aliases { get; init; } = [];
    [MaxLength(MailInventoryLimits.MaxDomains)]
    public List<MailDkimKeyDto> DkimKeys { get; init; } = [];
    public MailTlsStateDto Tls { get; init; } = new();
    public MailSpamFilterStateDto SpamFilter { get; init; } = new();
    public MailDeliveryStateDto Delivery { get; init; } = new();
    [MaxLength(MailInventoryLimits.MaxDiagnostics)]
    [MaxItemStringLength(500)]
    public List<string> Diagnostics { get; init; } = [];
}

// --- Domain info ---

public sealed record MailDomainDto
{
    public int Id { get; init; }
    [StringLength(253)]
    public string Name { get; init; } = string.Empty;
    public bool IsActive { get; init; } = true;
    [StringLength(63)]
    public string DkimSelector { get; init; } = "default";
    public bool HasSpf { get; init; }
    public bool HasDkim { get; init; }
    public bool HasDmarc { get; init; }
    public MailRecordSource Source { get; init; }
    /// <summary>Set when the server stopped reporting the row (the reconciliation deactivated it).</summary>
    public DateTime? MissingSince { get; init; }
    public DateTime CreatedAt { get; init; }
}

// --- Account info ---

public sealed record MailAccountDto
{
    public int Id { get; init; }
    [StringLength(254)]
    public string Email { get; init; } = string.Empty;
    [StringLength(253)]
    public string Domain { get; init; } = string.Empty;
    public bool IsActive { get; init; } = true;
    public int QuotaMb { get; init; }
    public int UsedMb { get; init; }
    public MailRecordSource Source { get; init; }
    /// <summary>Set when the server stopped reporting the row (the reconciliation deactivated it).</summary>
    public DateTime? MissingSince { get; init; }
    public DateTime CreatedAt { get; init; }
}

// --- Queue item ---

public sealed record MailQueueItemDto
{
    public string Id { get; init; } = string.Empty;
    public string Sender { get; init; } = string.Empty;
    public string Recipient { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public DateTime ArrivalTime { get; init; }
    public string Status { get; init; } = string.Empty;
}

// --- Action request ---

public sealed record MailActionRequest
{
    [Required]
    public Aetheus.Shared.Components.Mail.MailAction Action { get; init; }
}

// --- Domain requests ---

public sealed record CreateMailDomainRequest
{
    [Required]
    [StringLength(253, MinimumLength = 3)]
    [RegularExpression(@"^[a-zA-Z0-9]([a-zA-Z0-9-]*[a-zA-Z0-9])?(\.[a-zA-Z0-9]([a-zA-Z0-9-]*[a-zA-Z0-9])?)*\.[a-zA-Z]{2,}$")]
    public string Name { get; init; } = string.Empty;

    [StringLength(63, MinimumLength = 1)]
    [RegularExpression(@"^[a-zA-Z0-9_-]+$")]
    public string DkimSelector { get; init; } = "default";
}

public sealed record UpdateMailDomainRequest
{
    public bool? IsActive { get; init; }

    [StringLength(63, MinimumLength = 1)]
    [RegularExpression(@"^[a-zA-Z0-9_-]+$")]
    public string? DkimSelector { get; init; }
}

// --- Account requests ---

public sealed record CreateMailAccountRequest
{
    [Required]
    [EmailAddress]
    [StringLength(254, MinimumLength = 5)]
    public string Email { get; init; } = string.Empty;

    [Required]
    [StringLength(PasswordPolicy.MaximumLength, MinimumLength = PasswordPolicy.MinimumLength)]
    public string Password { get; init; } = string.Empty;

    [Range(0, 102400)]
    public int QuotaMb { get; init; } = 1024;
}

/// <summary>Creates a mailbox whose password Aetheus generates itself and stores as a secret of the vault chosen,
/// under <see cref="VaultKey"/>. The request carries no password and the answer never returns one.</summary>
public sealed record CreateMailAccountWithVaultPasswordRequest
{
    /// <summary>The key the password is stored under when the user keeps the proposed one.</summary>
    public const string DefaultVaultKey = "SMTP_PASSWORD";

    /// <summary>Same bound as a vault secret key (<c>KeyValueRequest.Key</c>).</summary>
    public const int VaultKeyMaxLength = 100;

    [Required]
    [EmailAddress]
    [StringLength(254, MinimumLength = 5)]
    public string Email { get; init; } = string.Empty;

    [Range(0, 102400)]
    public int QuotaMb { get; init; } = 1024;

    [Range(1, int.MaxValue)]
    public int VaultId { get; init; }

    [Required]
    [StringLength(VaultKeyMaxLength)]
    public string VaultKey { get; init; } = DefaultVaultKey;
}

/// <summary>The mailbox created and where its generated password was stored; never the password itself.</summary>
public sealed record MailAccountWithVaultPasswordDto
{
    public MailAccountDto Account { get; init; } = new();
    public int VaultId { get; init; }
    [StringLength(100)]
    public string VaultName { get; init; } = string.Empty;
    [StringLength(CreateMailAccountWithVaultPasswordRequest.VaultKeyMaxLength)]
    public string VaultKey { get; init; } = string.Empty;
}

/// <summary>Changes the password of an existing mailbox to one Aetheus generates itself and stores in the vault chosen,
/// under <see cref="VaultKey"/>: a key the vault already holds is rotated (a "Rotated" version is recorded in its
/// history, nothing is deleted), a key it does not hold is created. The request carries no password and the answer never returns one.</summary>
public sealed record ChangeMailAccountPasswordWithVaultRequest
{
    [Range(1, int.MaxValue)]
    public int VaultId { get; init; }

    [Required]
    [StringLength(CreateMailAccountWithVaultPasswordRequest.VaultKeyMaxLength)]
    public string VaultKey { get; init; } = CreateMailAccountWithVaultPasswordRequest.DefaultVaultKey;
}

/// <summary>Recette R-33: tests, without changing anything, whether Dovecot accepts the value the vault holds under
/// <see cref="VaultKey"/> as the password of an existing mailbox. The back reads the value itself; the request carries
/// no password and the answer is the id of the test task, whose output says <c>AUTH accepted</c> or
/// <c>AUTH refused</c>.</summary>
public sealed record TestMailAccountVaultPasswordRequest
{
    [Range(1, int.MaxValue)]
    public int VaultId { get; init; }

    [Required]
    [StringLength(CreateMailAccountWithVaultPasswordRequest.VaultKeyMaxLength)]
    public string VaultKey { get; init; } = CreateMailAccountWithVaultPasswordRequest.DefaultVaultKey;
}

/// <summary>The mailbox whose password change was queued and where the generated password was stored; never the
/// password itself. <see cref="RotatedExisting"/> says whether the key already existed (rotated) or was created.</summary>
public sealed record MailAccountPasswordInVaultDto
{
    public MailAccountDto Account { get; init; } = new();
    public int VaultId { get; init; }
    [StringLength(100)]
    public string VaultName { get; init; } = string.Empty;
    [StringLength(CreateMailAccountWithVaultPasswordRequest.VaultKeyMaxLength)]
    public string VaultKey { get; init; } = string.Empty;
    public bool RotatedExisting { get; init; }
}

public sealed record UpdateMailAccountRequest
{
    public bool? IsActive { get; init; }

    [Range(0, 102400)]
    public int? QuotaMb { get; init; }

    [StringLength(PasswordPolicy.MaximumLength, MinimumLength = PasswordPolicy.MinimumLength)]
    public string? NewPassword { get; init; }
}

// --- Log request ---

public sealed record MailLogRequest
{
    [Required]
    [StringLength(20)]
    [RegularExpression("^(postfix|dovecot|opendkim|rspamd)$")]
    public string LogType { get; init; } = "postfix";

    [Range(1, 2000)]
    public int Lines { get; init; } = 100;

    /// <summary>Optional literal filter (queue id, message-id token or address) applied to the last 7 days.</summary>
    [StringLength(64)]
    [RegularExpression("^[A-Za-z0-9._@<>=-]{1,64}$")]
    public string? Filter { get; init; }
}

// --- Setup wizard request ---

public sealed record MailSetupRequest
{
    [Required]
    [StringLength(253, MinimumLength = 3)]
    public string Hostname { get; init; } = string.Empty;

    [Required]
    [StringLength(253, MinimumLength = 3)]
    [RegularExpression(@"^[a-zA-Z0-9]([a-zA-Z0-9-]*[a-zA-Z0-9])?(\.[a-zA-Z0-9]([a-zA-Z0-9-]*[a-zA-Z0-9])?)*\.[a-zA-Z]{2,}$")]
    public string Domain { get; init; } = string.Empty;

    [StringLength(63, MinimumLength = 1)]
    public string DkimSelector { get; init; } = "default";

    [Required]
    [EmailAddress]
    [StringLength(254)]
    public string AdminEmail { get; init; } = string.Empty;

    [Required]
    [StringLength(PasswordPolicy.MaximumLength, MinimumLength = PasswordPolicy.MinimumLength)]
    public string AdminPassword { get; init; } = string.Empty;

    [Range(0, 102400)]
    public int QuotaMb { get; init; } = 1024;

    /// <summary>Installs rspamd + Redis with the stack and chains it after OpenDKIM.</summary>
    public bool EnableSpamFilter { get; init; } = true;
}

// --- DNS records response ---

public sealed record MailDnsRecordsDto
{
    public string Domain { get; init; } = string.Empty;
    public string SpfRecord { get; init; } = string.Empty;
    public string DkimRecord { get; init; } = string.Empty;
    public string DkimSelector { get; init; } = string.Empty;
    public string DkimPublicKey { get; init; } = string.Empty;
    /// <summary>Whether <see cref="DkimPublicKey"/> is known; when it is not, the DKIM record cannot be published yet.</summary>
    public MailDkimKeyStatus DkimKeyStatus { get; init; }
    public string DmarcRecord { get; init; } = string.Empty;
    public string MxRecord { get; init; } = string.Empty;
}

// --- Mail alias ---

public sealed record MailAliasDto
{
    public int Id { get; init; }
    [StringLength(254)]
    public string SourceEmail { get; init; } = string.Empty;
    [StringLength(254)]
    public string DestinationEmail { get; init; } = string.Empty;
    public bool IsActive { get; init; } = true;
    public MailRecordSource Source { get; init; }
    /// <summary>Set when the server stopped reporting the row (the reconciliation deactivated it).</summary>
    public DateTime? MissingSince { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed record CreateMailAliasRequest
{
    [Required]
    [EmailAddress]
    [StringLength(254, MinimumLength = 5)]
    public string SourceEmail { get; init; } = string.Empty;

    [Required]
    [EmailAddress]
    [StringLength(254, MinimumLength = 5)]
    public string DestinationEmail { get; init; } = string.Empty;
}

public sealed record UpdateMailAliasRequest
{
    public bool? IsActive { get; init; }

    [EmailAddress]
    [StringLength(254, MinimumLength = 5)]
    public string? DestinationEmail { get; init; }
}

// --- Mailbox quota usage ---

public sealed record MailboxQuotaDto
{
    public int AccountId { get; init; }
    public string Email { get; init; } = string.Empty;
    public int QuotaMb { get; init; }
    public int UsedMb { get; init; }
    public double UsagePercent => QuotaMb > 0 ? Math.Round(UsedMb * 100.0 / QuotaMb, 1) : 0;
}

// --- DKIM key rotation ---

public sealed record DkimRotationRequest
{
    [Required]
    [StringLength(63, MinimumLength = 1)]
    [RegularExpression(@"^[a-zA-Z0-9_-]+$")]
    public string NewSelector { get; init; } = string.Empty;
}

public sealed record DkimRotationResultDto
{
    public string Domain { get; init; } = string.Empty;
    public string OldSelector { get; init; } = string.Empty;
    public string NewSelector { get; init; } = string.Empty;
    public string DnsRecordName { get; init; } = string.Empty;
    public string DnsRecordValue { get; init; } = string.Empty;
}
