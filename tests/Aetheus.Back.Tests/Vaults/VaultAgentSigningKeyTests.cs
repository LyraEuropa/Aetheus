// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Vaults;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;

namespace Aetheus.Back.Tests;

/// <summary>R-23 / ADR-063: the vault generates the agent release signing key pair server-side, so the private key goes
/// from the server's memory into the vault's own save path (encrypted at rest, versioned and audited like any secret) and
/// is never part of an answer; a vault that already holds a key refuses without the explicit replacement.</summary>
public class VaultAgentSigningKeyTests
{
    private readonly IVaultRepository _repo = Substitute.For<IVaultRepository>();
    private readonly IEncryptionService _encryption = Substitute.For<IEncryptionService>();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly VaultService _service;
    private readonly List<string> _encrypted = [];
    private readonly List<VaultSecret> _added = [];

    public VaultAgentSigningKeyTests()
    {
        _encryption.EncryptValue(Arg.Any<string>()).Returns(call =>
        {
            _encrypted.Add(call.Arg<string>());
            return "enc:" + call.Arg<string>().Length;
        });
        _repo.AddSecretAsync(Arg.Any<VaultSecret>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var secret = call.Arg<VaultSecret>();
            secret.Id = 100 + _added.Count;
            _added.Add(secret);
            return Task.CompletedTask;
        });
        // A transaction depth the tests read: what is read or written while it is open is part of the unit of work.
        var transaction = Substitute.For<IDbTransactionScope>();
        transaction.BeginTransactionAsync(Arg.Any<CancellationToken>()).Returns(_ => { _depth++; return Task.CompletedTask; });
        transaction.CommitAsync(Arg.Any<CancellationToken>()).Returns(_ => { _depth--; return Task.CompletedTask; });
        transaction.RollbackAsync(Arg.Any<CancellationToken>()).Returns(_ => { _depth--; return Task.CompletedTask; });
        _audit.LogAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call => { _auditDepths[call.ArgAt<string>(0)] = _depth; return Task.CompletedTask; });
        _service = new VaultService(_repo, _encryption, transaction, _audit,
            Substitute.For<IEntityChangeNotifier>(), TimeProvider.System, Substitute.For<IMemoryCache>());
    }

    private int _depth;
    private int _detailReadDepth = -1;
    private readonly Dictionary<string, int> _auditDepths = [];

    /// <summary>The vault as the repository returns it, for the detail read and for the secret save path alike.</summary>
    private Vault VaultHolding(params string[] keys)
    {
        var vault = new Vault
        {
            Id = 1,
            Name = "aetheus.agent",
            Secrets = [.. keys.Select((key, index) => new VaultSecret { Id = index + 1, VaultId = 1, Key = key, EncryptedValue = "enc-old" })]
        };
        _repo.FindVaultAsync(1, Arg.Any<CancellationToken>()).Returns(vault);
        _repo.GetVaultDetailAsync(1, Arg.Any<CancellationToken>()).Returns(_ => { _detailReadDepth = _depth; return vault; });
        return vault;
    }

    [Fact]
    public async Task Generate_StoresBothHalvesThroughTheSecretSavePath_AndAnswersThePublicHalfOnly()
    {
        VaultHolding();

        var answer = await _service.GenerateAgentSigningKeyAsync(1, replaceExisting: false, TestContext.Current.CancellationToken);

        // Created as secrets of this vault, encrypted by the vault's encryption service like any secret.
        Assert.Equal([AgentSigningVaultKeys.PrivateKey, AgentSigningVaultKeys.PublicKey], _added.Select(secret => secret.Key));
        Assert.All(_added, secret => Assert.Equal(1, secret.VaultId));
        Assert.Equal(2, _encrypted.Count);
        Assert.All(_added, secret => Assert.StartsWith("enc:", secret.EncryptedValue, StringComparison.Ordinal));
        await _repo.Received(2).AddSecretVersionAsync(
            Arg.Is<VaultSecretVersion>(version => version.ChangeType == ChangeType.Created), Arg.Any<CancellationToken>());

        // The first stored value is the private key (PKCS#8 base64), the second the public entry the answer carries.
        var privateKey = _encrypted[0];
        Assert.Equal(_encrypted[1], answer.PublicEntryJson);
        Assert.False(answer.ReplacedExisting);
        Assert.Matches("^[0-9a-f]{32}$", answer.KeyId);

        // Nothing of the private key leaves in the answer.
        Assert.DoesNotContain(privateKey, JsonSerializer.Serialize(answer), StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, answer.PublicEntryJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generate_AuditsTheKeyId_NeverEitherHalf()
    {
        VaultHolding();

        var answer = await _service.GenerateAgentSigningKeyAsync(1, false, TestContext.Current.CancellationToken);

        await _audit.Received(1).LogAsync("GeneratedAgentSigningKey", "Vault", 1, answer.KeyId, Arg.Any<CancellationToken>());
        foreach (var value in _encrypted)
        {
            await _audit.DidNotReceive().LogAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(),
                Arg.Is<string>(detail => detail.Contains(value)), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task Generate_WhenTheVaultHoldsAKey_RefusesWithoutConfirmation_AndWritesNothing()
    {
        VaultHolding(AgentSigningVaultKeys.PrivateKey);

        var refusal = await Assert.ThrowsAsync<ConflictException>(() =>
            _service.GenerateAgentSigningKeyAsync(1, replaceExisting: false, TestContext.Current.CancellationToken));

        Assert.Equal("AgentSigningKeyExists", refusal.Code);
        Assert.Empty(_encrypted);
        await _repo.DidNotReceive().AddSecretAsync(Arg.Any<VaultSecret>(), Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().AddSecretVersionAsync(Arg.Any<VaultSecretVersion>(), Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().LogAsync("GeneratedAgentSigningKey", Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Generate_WithConfirmation_ReplacesBothHalves_AsRotations()
    {
        var vault = VaultHolding(AgentSigningVaultKeys.PrivateKey, AgentSigningVaultKeys.PublicKey);
        var oldPair = HoldOldPublicEntry(vault);
        _repo.FindSecretAsync(1, Arg.Any<CancellationToken>()).Returns(vault.Secrets[0]);
        _repo.FindSecretAsync(2, Arg.Any<CancellationToken>()).Returns(vault.Secrets[1]);
        _encryption.DecryptValue("enc-old").Returns("the-old-value");

        var answer = await _service.GenerateAgentSigningKeyAsync(1, replaceExisting: true, TestContext.Current.CancellationToken);

        Assert.True(answer.ReplacedExisting);
        Assert.Empty(_added);
        Assert.Equal(2, _encrypted.Count);
        Assert.All(vault.Secrets, secret => Assert.StartsWith("enc:", secret.EncryptedValue, StringComparison.Ordinal));
        await _repo.Received(2).AddSecretVersionAsync(
            Arg.Is<VaultSecretVersion>(version => version.ChangeType == ChangeType.Rotated), Arg.Any<CancellationToken>());
        Assert.NotEqual(oldPair.KeyId, answer.KeyId);
    }

    /// <summary>The old public entry is the vault's own: its key id is read before it is overwritten.</summary>
    private AgentSigningKeyPairGenerator.KeyPair HoldOldPublicEntry(Vault vault)
    {
        var oldPair = AgentSigningKeyPairGenerator.Generate("old");
        vault.Secrets[1].EncryptedValue = "enc-old-public";
        _encryption.DecryptValue("enc-old-public").Returns(oldPair.PublicEntryJson);
        return oldPair;
    }

    /// <summary>A replacement is not a first generation: it has its own action, with the old and the new key ids.</summary>
    [Fact]
    public async Task Replace_AuditsAReplacementWithTheOldAndTheNewKeyId_NotAFirstGeneration()
    {
        var vault = VaultHolding(AgentSigningVaultKeys.PrivateKey, AgentSigningVaultKeys.PublicKey);
        var oldPair = HoldOldPublicEntry(vault);
        _repo.FindSecretAsync(1, Arg.Any<CancellationToken>()).Returns(vault.Secrets[0]);
        _repo.FindSecretAsync(2, Arg.Any<CancellationToken>()).Returns(vault.Secrets[1]);
        _encryption.DecryptValue("enc-old").Returns("the-old-value");

        var answer = await _service.GenerateAgentSigningKeyAsync(1, replaceExisting: true, TestContext.Current.CancellationToken);

        await _audit.Received(1).LogAsync("ReplacedAgentSigningKey", "Vault", 1, $"old={oldPair.KeyId} new={answer.KeyId}", Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().LogAsync("GeneratedAgentSigningKey", Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        foreach (var value in _encrypted)
        {
            await _audit.DidNotReceive().LogAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int?>(),
                Arg.Is<string?>(detail => detail != null && detail.Contains(value)), Arg.Any<CancellationToken>());
        }
    }

    /// <summary>The old key id comes from the old public entry; when the vault holds none (or an unreadable one) the trail says so.</summary>
    [Fact]
    public async Task Replace_WithoutAReadablePublicEntry_AuditsAnUnknownOldKeyId()
    {
        var vault = VaultHolding(AgentSigningVaultKeys.PrivateKey);
        _repo.FindSecretAsync(1, Arg.Any<CancellationToken>()).Returns(vault.Secrets[0]);
        _encryption.DecryptValue("enc-old").Returns("the-old-value");

        var answer = await _service.GenerateAgentSigningKeyAsync(1, replaceExisting: true, TestContext.Current.CancellationToken);

        Assert.Equal([AgentSigningVaultKeys.PublicKey], _added.Select(secret => secret.Key));
        await _audit.Received(1).LogAsync("ReplacedAgentSigningKey", "Vault", 1, $"old=unknown new={answer.KeyId}", Arg.Any<CancellationToken>());
    }

    /// <summary>The 409 guard reads the secrets inside the transaction, and the audit entry is written inside it too, so
    /// a failure of either leaves neither the keys nor a trail of a generation that did not happen.</summary>
    [Fact]
    public async Task Generate_ReadsTheSecretsAndWritesTheAudit_InsideTheTransaction()
    {
        VaultHolding();

        await _service.GenerateAgentSigningKeyAsync(1, false, TestContext.Current.CancellationToken);

        Assert.True(_detailReadDepth > 0, "the existing secrets were read outside the transaction");
        Assert.True(_auditDepths["GeneratedAgentSigningKey"] > 0, "the audit entry was written outside the transaction");
        Assert.Equal(0, _depth);
    }

    [Fact]
    public async Task Generate_WhenTheGuardRefuses_ClosesTheTransactionWithoutAudit()
    {
        VaultHolding(AgentSigningVaultKeys.PrivateKey);

        await Assert.ThrowsAsync<ConflictException>(() => _service.GenerateAgentSigningKeyAsync(1, false, TestContext.Current.CancellationToken));

        Assert.True(_detailReadDepth > 0);
        Assert.Equal(0, _depth);
        Assert.Empty(_auditDepths);
    }

    [Fact]
    public async Task Generate_UnknownVault_IsNotFound()
    {
        _repo.GetVaultDetailAsync(9, Arg.Any<CancellationToken>()).Returns((Vault?)null);

        await Assert.ThrowsAsync<NotFoundException>(() =>
            _service.GenerateAgentSigningKeyAsync(9, false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Endpoint_WithoutWriteOnTheVault_IsForbidden_AndGeneratesNothing()
    {
        var service = Substitute.For<IVaultService>();
        var authz = Substitute.For<IResourceAuthorizationService>();
        authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Vault, 1, Permission.Write, Arg.Any<CancellationToken>()).Returns(false);

        var result = await Controller(service, authz).GenerateAgentSigningKey(
            1, new GenerateAgentSigningKeyRequest { ReplaceExisting = true }, TestContext.Current.CancellationToken);

        Assert.IsType<ForbidResult>(result.Result);
        await service.DidNotReceive().GenerateAgentSigningKeyAsync(Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Replacing overwrites a private key the caller has not read: Write alone is not enough, the permission to
    /// reveal secret values is also needed, and nothing is written without it.</summary>
    [Fact]
    public async Task Endpoint_WriteWithoutReveal_CannotReplace_AndWritesNothing()
    {
        var service = Substitute.For<IVaultService>();
        var authz = Substitute.For<IResourceAuthorizationService>();
        authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Vault, 1, Permission.Write, Arg.Any<CancellationToken>()).Returns(true);
        authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), PermissionKeys.VaultSecretReveal, 1, Arg.Any<CancellationToken>()).Returns(false);

        var result = await Controller(service, authz).GenerateAgentSigningKey(
            1, new GenerateAgentSigningKeyRequest { ReplaceExisting = true }, TestContext.Current.CancellationToken);

        Assert.IsType<ForbidResult>(result.Result);
        await service.DidNotReceive().GenerateAgentSigningKeyAsync(Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A first generation overwrites nothing: Write is all it takes.</summary>
    [Fact]
    public async Task Endpoint_WriteWithoutReveal_CanGenerateTheFirstKey()
    {
        var service = Substitute.For<IVaultService>();
        service.GenerateAgentSigningKeyAsync(1, false, Arg.Any<CancellationToken>())
            .Returns(new AgentSigningKeyDto { PublicEntryJson = "{}", KeyId = new string('a', 32) });
        var authz = Substitute.For<IResourceAuthorizationService>();
        authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Vault, 1, Permission.Write, Arg.Any<CancellationToken>()).Returns(true);
        authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), PermissionKeys.VaultSecretReveal, 1, Arg.Any<CancellationToken>()).Returns(false);

        var result = await Controller(service, authz).GenerateAgentSigningKey(
            1, new GenerateAgentSigningKeyRequest { ReplaceExisting = false }, TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result.Result);
    }

    [Fact]
    public async Task Endpoint_WithWrite_PassesTheConfirmation_AndIsNeverCached()
    {
        var service = Substitute.For<IVaultService>();
        service.GenerateAgentSigningKeyAsync(1, true, Arg.Any<CancellationToken>())
            .Returns(new AgentSigningKeyDto { PublicEntryJson = "{}", KeyId = new string('a', 32), ReplacedExisting = true });
        var authz = Substitute.For<IResourceAuthorizationService>();
        authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Vault, 1, Permission.Write, Arg.Any<CancellationToken>()).Returns(true);
        authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), PermissionKeys.VaultSecretReveal, 1, Arg.Any<CancellationToken>()).Returns(true);
        var controller = Controller(service, authz);

        var result = await controller.GenerateAgentSigningKey(
            1, new GenerateAgentSigningKeyRequest { ReplaceExisting = true }, TestContext.Current.CancellationToken);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.True(Assert.IsType<AgentSigningKeyDto>(ok.Value).ReplacedExisting);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    /// <summary>The answer type has no member that could carry the private key.</summary>
    [Fact]
    public void AnswerType_HasNoPrivateKeyMember()
    {
        var members = typeof(AgentSigningKeyDto).GetProperties().Select(property => property.Name).ToList();

        Assert.Equal(["PublicEntryJson", "KeyId", "ReplacedExisting"], members);
    }

    private static VaultsController Controller(IVaultService service, IResourceAuthorizationService authz) =>
        new(service, authz)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], "test"))
                }
            }
        };
}
