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

/// <summary>The password of an existing mailbox changed to one Aetheus generates and stores in the vault chosen: the
/// same value reaches the change-password call and the vault, never the answer; a key the vault holds is rotated
/// (never deleted), an absent key is created; a refused change leaves the vault untouched.</summary>
public sealed class MailVaultPasswordChangeServiceTests
{
    private const string Address = "wordmorrow@sonytumen.com";

    private readonly IMailService _mail = Substitute.For<IMailService>();
    private readonly IVaultService _vaults = Substitute.For<IVaultService>();
    private readonly MailVaultPasswordAccountService _sut;

    public MailVaultPasswordChangeServiceTests()
    {
        _mail.UpdateAccountAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<UpdateMailAccountRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new MailAccountDto { Id = call.ArgAt<int>(1), Email = Address });
        _vaults.RotateSecretAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<RotateVaultSecretRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new VaultSecretDto { Id = call.ArgAt<int>(1), Key = "SMTP_PASSWORD" });
        _sut = new MailVaultPasswordAccountService(_mail, _vaults);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ChangeMailAccountPasswordWithVaultRequest Request(string key = CreateMailAccountWithVaultPasswordRequest.DefaultVaultKey) =>
        new() { VaultId = 4, VaultKey = key };

    private void VaultHolds(params VaultSecretDto[] secrets) =>
        _vaults.GetVaultDetailAsync(4, Arg.Any<CancellationToken>())
            .Returns(new VaultDetailDto { Id = 4, Name = "wordmorrow.prod", Secrets = [.. secrets] });

    [Fact]
    public async Task KeyInTheVault_IsRotatedWithTheSamePasswordTheAccountGets_NeverAnswered()
    {
        var expiry = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        VaultHolds(new VaultSecretDto { Id = 31, Key = "SMTP_PASSWORD", ExpiresAt = expiry });
        UpdateMailAccountRequest? changed = null;
        await _mail.UpdateAccountAsync(3, 9, Arg.Do<UpdateMailAccountRequest>(request => changed = request), Arg.Any<CancellationToken>());
        RotateVaultSecretRequest? rotated = null;
        await _vaults.RotateSecretAsync(4, 31, Arg.Do<RotateVaultSecretRequest>(request => rotated = request), Arg.Any<CancellationToken>());

        var answer = await _sut.ChangePasswordAsync(3, 9, Request(), Ct);

        Assert.NotNull(changed);
        Assert.NotNull(changed!.NewPassword);
        Assert.Equal(40, changed.NewPassword!.Length);
        Assert.Null(changed.IsActive);
        Assert.Null(changed.QuotaMb);
        Assert.NotNull(rotated);
        Assert.Equal(changed.NewPassword, rotated!.Value);
        Assert.Equal(expiry, rotated.ExpiresAt);
        await _vaults.DidNotReceive().CreateSecretAsync(Arg.Any<int>(), Arg.Any<CreateVaultSecretRequest>(), Arg.Any<CancellationToken>());
        await _vaults.DidNotReceive().DeleteSecretAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _vaults.DidNotReceive().PurgeHistoricalSecretVersionsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>());

        Assert.True(answer.RotatedExisting);
        Assert.Equal(9, answer.Account.Id);
        Assert.Equal("wordmorrow.prod", answer.VaultName);
        Assert.Equal("SMTP_PASSWORD", answer.VaultKey);
        Assert.DoesNotContain(changed.NewPassword, JsonSerializer.Serialize(answer), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeyAbsentFromTheVault_IsCreatedWithTheSamePasswordTheAccountGets()
    {
        VaultHolds(new VaultSecretDto { Id = 31, Key = "API_TOKEN" });
        UpdateMailAccountRequest? changed = null;
        await _mail.UpdateAccountAsync(3, 9, Arg.Do<UpdateMailAccountRequest>(request => changed = request), Arg.Any<CancellationToken>());
        CreateVaultSecretRequest? stored = null;
        await _vaults.CreateSecretAsync(4, Arg.Do<CreateVaultSecretRequest>(request => stored = request), Arg.Any<CancellationToken>());

        var answer = await _sut.ChangePasswordAsync(3, 9, Request("  MAIL_PASSWORD  "), Ct);

        Assert.NotNull(stored);
        Assert.Equal("MAIL_PASSWORD", stored!.Key);
        Assert.Equal(changed!.NewPassword, stored.Value);
        Assert.False(answer.RotatedExisting);
        Assert.Equal("MAIL_PASSWORD", answer.VaultKey);
        await _vaults.DidNotReceive().RotateSecretAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<RotateVaultSecretRequest>(), Arg.Any<CancellationToken>());
        Assert.DoesNotContain(changed.NewPassword!, JsonSerializer.Serialize(answer), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeyRemovedBetweenTheReadAndTheRotation_IsCreatedInstead()
    {
        VaultHolds(new VaultSecretDto { Id = 31, Key = "SMTP_PASSWORD" });
        _vaults.RotateSecretAsync(4, 31, Arg.Any<RotateVaultSecretRequest>(), Arg.Any<CancellationToken>()).Returns((VaultSecretDto?)null);

        var answer = await _sut.ChangePasswordAsync(3, 9, Request(), Ct);

        Assert.False(answer.RotatedExisting);
        await _vaults.Received(1).CreateSecretAsync(4, Arg.Is<CreateVaultSecretRequest>(secret => secret.Key == "SMTP_PASSWORD"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TwoChanges_GenerateTwoDifferentPasswords()
    {
        VaultHolds();
        var passwords = new List<string>();
        await _mail.UpdateAccountAsync(3, 9, Arg.Do<UpdateMailAccountRequest>(request => passwords.Add(request.NewPassword!)), Arg.Any<CancellationToken>());

        await _sut.ChangePasswordAsync(3, 9, Request(), Ct);
        await _sut.ChangePasswordAsync(3, 9, Request(), Ct);

        Assert.Equal(2, passwords.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task RefusedChange_LeavesTheVaultUntouched()
    {
        VaultHolds(new VaultSecretDto { Id = 31, Key = "SMTP_PASSWORD" });
        _mail.UpdateAccountAsync(3, 9, Arg.Any<UpdateMailAccountRequest>(), Arg.Any<CancellationToken>())
            .Returns<MailAccountDto>(_ => throw new NotFoundException("Mail account not found"));

        await Assert.ThrowsAsync<NotFoundException>(() => _sut.ChangePasswordAsync(3, 9, Request(), Ct));

        await _vaults.DidNotReceive().CreateSecretAsync(Arg.Any<int>(), Arg.Any<CreateVaultSecretRequest>(), Arg.Any<CancellationToken>());
        await _vaults.DidNotReceive().RotateSecretAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<RotateVaultSecretRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownVault_IsRefused_BeforeAnyChangeIsQueued()
    {
        _vaults.GetVaultDetailAsync(4, Arg.Any<CancellationToken>()).Returns((VaultDetailDto?)null);

        await Assert.ThrowsAsync<NotFoundException>(() => _sut.ChangePasswordAsync(3, 9, Request(), Ct));

        await _mail.DidNotReceive().UpdateAccountAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<UpdateMailAccountRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BlankKey_IsRefused_BeforeAnyChangeIsQueued()
    {
        await Assert.ThrowsAsync<BadRequestException>(() => _sut.ChangePasswordAsync(3, 9, Request("   "), Ct));

        await _mail.DidNotReceive().UpdateAccountAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<UpdateMailAccountRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Through the real vault service: the existing secret gets the generated value encrypted, a "Rotated"
    /// version is recorded and nothing is removed.</summary>
    [Fact]
    public async Task ThroughTheRealVault_TheExistingSecretIsRotatedEncrypted_AndVersioned()
    {
        var repo = Substitute.For<IVaultRepository>();
        var encryption = Substitute.For<IEncryptionService>();
        encryption.EncryptValue(Arg.Any<string>()).Returns(call => "enc:" + call.Arg<string>());
        encryption.DecryptValue("enc:old").Returns("old");
        var secret = new VaultSecret { Id = 31, VaultId = 4, Key = "SMTP_PASSWORD", EncryptedValue = "enc:old" };
        var vault = new Vault { Id = 4, Name = "wordmorrow.prod", Secrets = [secret] };
        repo.GetVaultDetailAsync(4, Arg.Any<CancellationToken>()).Returns(vault);
        repo.FindVaultAsync(4, Arg.Any<CancellationToken>()).Returns(vault);
        repo.FindSecretAsync(31, Arg.Any<CancellationToken>()).Returns(secret);
        repo.GetNextVersionAsync(31, Arg.Any<CancellationToken>()).Returns(2);
        var realVaults = new VaultService(repo, encryption, Substitute.For<IDbTransactionScope>(), Substitute.For<IAuditService>(),
            Substitute.For<IEntityChangeNotifier>(), TimeProvider.System, Substitute.For<IMemoryCache>());
        UpdateMailAccountRequest? changed = null;
        await _mail.UpdateAccountAsync(3, 9, Arg.Do<UpdateMailAccountRequest>(request => changed = request), Arg.Any<CancellationToken>());

        var answer = await new MailVaultPasswordAccountService(_mail, realVaults).ChangePasswordAsync(3, 9, Request(), Ct);

        Assert.True(answer.RotatedExisting);
        Assert.Equal("enc:" + changed!.NewPassword, secret.EncryptedValue);
        await repo.Received(1).AddSecretVersionAsync(
            Arg.Is<VaultSecretVersion>(version => version.VaultSecretId == 31 && version.Version == 2 && version.ChangeType == ChangeType.Rotated),
            Arg.Any<CancellationToken>());
        await repo.DidNotReceive().AddSecretAsync(Arg.Any<VaultSecret>(), Arg.Any<CancellationToken>());
        await repo.DidNotReceive().RemoveSecretAsync(Arg.Any<VaultSecret>(), Arg.Any<CancellationToken>());
    }
}

/// <summary>The password-change endpoint takes both rights: writing the server and writing the vault; a refusal queues
/// nothing and writes nothing.</summary>
public sealed class MailVaultPasswordChangeControllerTests
{
    private readonly IMailVaultPasswordAccountService _service = Substitute.For<IMailVaultPasswordAccountService>();
    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();
    private readonly MailVaultPasswordAccountController _sut;

    public MailVaultPasswordChangeControllerTests()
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
        _service.ChangePasswordAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<ChangeMailAccountPasswordWithVaultRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MailAccountPasswordInVaultDto { VaultId = 4, VaultName = "wordmorrow.prod", VaultKey = "SMTP_PASSWORD", RotatedExisting = true });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ChangeMailAccountPasswordWithVaultRequest Request = new() { VaultId = 4 };

    private void Allow(ResourceType type, int id, bool allowed) =>
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), type, id, Permission.Write, Arg.Any<CancellationToken>()).Returns(allowed);

    [Fact]
    public async Task CallerWhoCannotWriteTheVault_IsForbidden_AndNothingIsChanged()
    {
        Allow(ResourceType.Server, 1, true);
        Allow(ResourceType.Vault, 4, false);

        var result = await _sut.ChangePassword(1, 9, Request, Ct);

        Assert.IsType<ForbidResult>(result.Result);
        await _service.DidNotReceive().ChangePasswordAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<ChangeMailAccountPasswordWithVaultRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CallerWhoCannotWriteTheServer_IsForbidden_AndNothingIsChanged()
    {
        Allow(ResourceType.Server, 1, false);
        Allow(ResourceType.Vault, 4, true);

        var result = await _sut.ChangePassword(1, 9, Request, Ct);

        Assert.IsType<ForbidResult>(result.Result);
        await _service.DidNotReceive().ChangePasswordAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<ChangeMailAccountPasswordWithVaultRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CallerWhoWritesBoth_GetsTheVaultAndKey_NotCached()
    {
        Allow(ResourceType.Server, 1, true);
        Allow(ResourceType.Vault, 4, true);

        var result = await _sut.ChangePassword(1, 9, Request, Ct);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var body = Assert.IsType<MailAccountPasswordInVaultDto>(ok.Value);
        Assert.Equal("SMTP_PASSWORD", body.VaultKey);
        Assert.True(body.RotatedExisting);
        Assert.Equal("no-store", _sut.Response.Headers.CacheControl.ToString());
        await _service.Received(1).ChangePasswordAsync(1, 9, Request, Arg.Any<CancellationToken>());
    }
}
