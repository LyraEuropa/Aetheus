// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Mail;
using Aetheus.Back.Components.Vaults;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;

namespace Aetheus.Back.Tests;

/// <summary>A mailbox created with a password Aetheus generates and stores in the vault chosen: the value reaches the
/// account task and the vault, never the answer; a caller who cannot write the vault creates nothing; a key the vault
/// already holds is refused (409) before anything is created, never overwritten.</summary>
public sealed class MailVaultPasswordAccountServiceTests
{
    private const string Address = "wordmorrow@example.org";

    private readonly IMailService _mail = Substitute.For<IMailService>();
    private readonly IVaultService _vaults = Substitute.For<IVaultService>();
    private readonly MailVaultPasswordAccountService _sut;

    public MailVaultPasswordAccountServiceTests()
    {
        _mail.CreateAccountAsync(Arg.Any<int>(), Arg.Any<CreateMailAccountRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new MailAccountDto { Id = 9, Email = call.Arg<CreateMailAccountRequest>().Email });
        _sut = new MailVaultPasswordAccountService(_mail, _vaults);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CreateMailAccountWithVaultPasswordRequest Request(string key = CreateMailAccountWithVaultPasswordRequest.DefaultVaultKey) =>
        new() { Email = Address, QuotaMb = 500, VaultId = 4, VaultKey = key };

    private void VaultHolds(params VaultSecretDto[] secrets) =>
        _vaults.GetVaultDetailAsync(4, Arg.Any<CancellationToken>())
            .Returns(new VaultDetailDto { Id = 4, Name = "wordmorrow.prod", Secrets = [.. secrets] });

    [Fact]
    public async Task GeneratedPassword_GoesToTheAccount_AndToTheVaultUnderTheKey_NeverToTheAnswer()
    {
        VaultHolds();
        CreateMailAccountRequest? created = null;
        await _mail.CreateAccountAsync(3, Arg.Do<CreateMailAccountRequest>(request => created = request), Arg.Any<CancellationToken>());
        CreateVaultSecretRequest? stored = null;
        await _vaults.CreateSecretAsync(4, Arg.Do<CreateVaultSecretRequest>(request => stored = request), Arg.Any<CancellationToken>());

        var answer = await _sut.CreateAsync(3, Request(), Ct);

        Assert.NotNull(created);
        Assert.Equal(Address, created!.Email);
        Assert.Equal(500, created.QuotaMb);
        Assert.Equal(40, created.Password.Length);
        Assert.NotNull(stored);
        Assert.Equal("SMTP_PASSWORD", stored!.Key);
        Assert.Equal(created.Password, stored.Value);
        await _vaults.DidNotReceive().RotateSecretAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<RotateVaultSecretRequest>(), Arg.Any<CancellationToken>());

        Assert.Equal("wordmorrow.prod", answer.VaultName);
        Assert.Equal("SMTP_PASSWORD", answer.VaultKey);
        Assert.DoesNotContain(created.Password, JsonSerializer.Serialize(answer), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoCreations_GenerateTwoDifferentPasswords()
    {
        VaultHolds();
        var passwords = new List<string>();
        await _mail.CreateAccountAsync(3, Arg.Do<CreateMailAccountRequest>(request => passwords.Add(request.Password)), Arg.Any<CancellationToken>());

        await _sut.CreateAsync(3, Request(), Ct);
        await _sut.CreateAsync(3, Request(), Ct);

        Assert.Equal(2, passwords.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task KeyAlreadyInTheVault_IsRefusedWithAConflict_BeforeAnyAccountIsCreated_AndNothingIsOverwritten()
    {
        VaultHolds(new VaultSecretDto { Id = 31, Key = "SMTP_PASSWORD" });

        var conflict = await Assert.ThrowsAsync<ConflictException>(() => _sut.CreateAsync(3, Request(), Ct));

        Assert.Equal(MailVaultPasswordAccountService.KeyExistsCode, conflict.Code);
        await _mail.DidNotReceive().CreateAccountAsync(Arg.Any<int>(), Arg.Any<CreateMailAccountRequest>(), Arg.Any<CancellationToken>());
        await _vaults.DidNotReceive().CreateSecretAsync(Arg.Any<int>(), Arg.Any<CreateVaultSecretRequest>(), Arg.Any<CancellationToken>());
        await _vaults.DidNotReceive().RotateSecretAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<RotateVaultSecretRequest>(), Arg.Any<CancellationToken>());
        await _vaults.DidNotReceive().UpdateSecretAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<UpdateVaultSecretRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task KeyIsTrimmed_AndAnotherKeyOfTheVault_DoesNotConflict()
    {
        VaultHolds(new VaultSecretDto { Id = 31, Key = "API_TOKEN" });

        var answer = await _sut.CreateAsync(3, Request("  MAIL_PASSWORD  "), Ct);

        Assert.Equal("MAIL_PASSWORD", answer.VaultKey);
        await _vaults.Received(1).CreateSecretAsync(4, Arg.Is<CreateVaultSecretRequest>(secret => secret.Key == "MAIL_PASSWORD"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownVault_IsRefused_BeforeAnyAccountIsCreated()
    {
        _vaults.GetVaultDetailAsync(4, Arg.Any<CancellationToken>()).Returns((VaultDetailDto?)null);

        await Assert.ThrowsAsync<NotFoundException>(() => _sut.CreateAsync(3, Request(), Ct));

        await _mail.DidNotReceive().CreateAccountAsync(Arg.Any<int>(), Arg.Any<CreateMailAccountRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefusedAccountCreation_LeavesTheVaultUntouched()
    {
        VaultHolds();
        _mail.CreateAccountAsync(3, Arg.Any<CreateMailAccountRequest>(), Arg.Any<CancellationToken>())
            .Returns<MailAccountDto>(_ => throw new BadRequestException("Domain 'example.org' is not configured on this server."));

        await Assert.ThrowsAsync<BadRequestException>(() => _sut.CreateAsync(3, Request(), Ct));

        await _vaults.DidNotReceive().CreateSecretAsync(Arg.Any<int>(), Arg.Any<CreateVaultSecretRequest>(), Arg.Any<CancellationToken>());
        await _vaults.DidNotReceive().RotateSecretAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<RotateVaultSecretRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BlankKey_IsRefused_BeforeAnyAccountIsCreated()
    {
        await Assert.ThrowsAsync<BadRequestException>(() => _sut.CreateAsync(3, Request("   "), Ct));

        await _mail.DidNotReceive().CreateAccountAsync(Arg.Any<int>(), Arg.Any<CreateMailAccountRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Through the real vault service: the generated value is stored encrypted, never in clear.</summary>
    [Fact]
    public async Task ThroughTheRealVault_TheSecretIsStoredEncrypted()
    {
        var repo = Substitute.For<IVaultRepository>();
        var encryption = Substitute.For<IEncryptionService>();
        encryption.EncryptValue(Arg.Any<string>()).Returns(call => "enc:" + call.Arg<string>());
        var vault = new Vault { Id = 4, Name = "wordmorrow.prod", Secrets = [] };
        repo.GetVaultDetailAsync(4, Arg.Any<CancellationToken>()).Returns(vault);
        repo.FindVaultAsync(4, Arg.Any<CancellationToken>()).Returns(vault);
        var transaction = Substitute.For<IDbTransactionScope>();
        var realVaults = new VaultService(repo, encryption, transaction, Substitute.For<IAuditService>(),
            Substitute.For<IEntityChangeNotifier>(), TimeProvider.System, Substitute.For<IMemoryCache>());
        CreateMailAccountRequest? created = null;
        await _mail.CreateAccountAsync(3, Arg.Do<CreateMailAccountRequest>(request => created = request), Arg.Any<CancellationToken>());

        var answer = await new MailVaultPasswordAccountService(_mail, realVaults).CreateAsync(3, Request(), Ct);

        Assert.Equal("SMTP_PASSWORD", answer.VaultKey);
        await repo.Received(1).AddSecretAsync(
            Arg.Is<VaultSecret>(secret => secret.Key == "SMTP_PASSWORD" && secret.EncryptedValue == "enc:" + created!.Password),
            Arg.Any<CancellationToken>());
    }
}

/// <summary>The endpoint takes both rights: writing the server and writing the vault; a refusal creates nothing.</summary>
public sealed class MailVaultPasswordAccountControllerTests
{
    private readonly IMailVaultPasswordAccountService _service = Substitute.For<IMailVaultPasswordAccountService>();
    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();
    private readonly MailVaultPasswordAccountController _sut;

    public MailVaultPasswordAccountControllerTests()
    {
        _sut = new MailVaultPasswordAccountController(_service, _authz)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "writer")], "test"))
                }
            }
        };
        _service.CreateAsync(Arg.Any<int>(), Arg.Any<CreateMailAccountWithVaultPasswordRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MailAccountWithVaultPasswordDto { VaultId = 4, VaultName = "wordmorrow.prod", VaultKey = "SMTP_PASSWORD" });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly CreateMailAccountWithVaultPasswordRequest Request =
        new() { Email = "wordmorrow@example.org", VaultId = 4 };

    private void Allow(ResourceType type, int id, bool allowed) =>
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), type, id, Permission.Write, Arg.Any<CancellationToken>()).Returns(allowed);

    [Fact]
    public async Task CallerWhoCannotWriteTheVault_IsForbidden_AndNoAccountIsCreated()
    {
        Allow(ResourceType.Server, 1, true);
        Allow(ResourceType.Vault, 4, false);

        var result = await _sut.Create(1, Request, Ct);

        Assert.IsType<ForbidResult>(result.Result);
        await _service.DidNotReceive().CreateAsync(Arg.Any<int>(), Arg.Any<CreateMailAccountWithVaultPasswordRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CallerWhoCannotWriteTheServer_IsForbidden_AndNoAccountIsCreated()
    {
        Allow(ResourceType.Server, 1, false);
        Allow(ResourceType.Vault, 4, true);

        var result = await _sut.Create(1, Request, Ct);

        Assert.IsType<ForbidResult>(result.Result);
        await _service.DidNotReceive().CreateAsync(Arg.Any<int>(), Arg.Any<CreateMailAccountWithVaultPasswordRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CallerWhoWritesBoth_GetsTheVaultAndKey_NotCached()
    {
        Allow(ResourceType.Server, 1, true);
        Allow(ResourceType.Vault, 4, true);

        var result = await _sut.Create(1, Request, Ct);

        var created = Assert.IsType<CreatedResult>(result.Result);
        var body = Assert.IsType<MailAccountWithVaultPasswordDto>(created.Value);
        Assert.Equal("SMTP_PASSWORD", body.VaultKey);
        Assert.Equal("no-store", _sut.Response.Headers.CacheControl.ToString());
        await _service.Received(1).CreateAsync(1, Request, Arg.Any<CancellationToken>());
    }

    /// <summary>Multi-tenant isolation through the real authorization service: a contributor of organization 2 who
    /// writes the server is refused a vault organization 3 owns, and nothing is created.</summary>
    [Fact]
    public async Task VaultOfAnotherOrganization_IsForbidden_ThroughTheRealAuthorization_AndNoAccountIsCreated()
    {
        var permissions = Substitute.For<IPermissionRepository>();
        permissions.GetRoleIdsForUserAsync("writer", Arg.Any<CancellationToken>()).Returns([]);
        permissions.GetOrganizationRoleGrantsAsync("writer", Arg.Any<CancellationToken>())
            .Returns([new OrganizationRoleGrant(2, 7, RoleNames.Contributor)]);
        permissions.GetResourceOrganizationIdAsync(ResourceType.Server, 1, Arg.Any<CancellationToken>()).Returns(2);
        permissions.GetResourceOrganizationIdAsync(ResourceType.Vault, 5, Arg.Any<CancellationToken>()).Returns(3);
        permissions.HasPermissionAsync(Arg.Any<List<int>>(), Arg.Any<ResourceType>(), Arg.Any<int?>(), Permission.Write,
            Arg.Any<CancellationToken>()).Returns(true);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var realAuthz = new ResourceAuthorizationService(permissions, cache, new AuthzCacheEvictor(), new OrganizationSelection());
        var sut = new MailVaultPasswordAccountController(_service, realAuthz) { ControllerContext = _sut.ControllerContext };

        var result = await sut.Create(1, Request with { VaultId = 5 }, Ct);

        Assert.IsType<ForbidResult>(result.Result);
        Assert.True(await realAuthz.HasPermissionAsync(_sut.User, ResourceType.Server, 1, Permission.Write, ct: Ct));
        await _service.DidNotReceive().CreateAsync(Arg.Any<int>(), Arg.Any<CreateMailAccountWithVaultPasswordRequest>(), Arg.Any<CancellationToken>());
    }
}
