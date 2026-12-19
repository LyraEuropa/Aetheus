// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Mail;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Components.Vaults;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Aetheus.Back.Tests;

/// <summary>Recette R-33: the value a vault holds is tested as the password of a mailbox. It goes from the vault's
/// decryption path to the encrypted task environment only, never to the task's command, the answer, the audit or an
/// exception message; an unknown account, vault or key is refused with 404 and a value that is not a mailbox password
/// with 400, before anything is queued.</summary>
public sealed class MailVaultPasswordTestServiceTests
{
    private const string Address = "wordmorrow@sonytumen.com";
    private const string VaultValue = "VaultValue-0123456789abcdEF";
    private const string EncryptedMarker = "ENCRYPTED:";

    private readonly IMailRepository _repo = Substitute.For<IMailRepository>();
    private readonly IServerRepository _servers = Substitute.For<IServerRepository>();
    private readonly ITaskService _tasks = Substitute.For<ITaskService>();
    private readonly IVaultService _vaults = Substitute.For<IVaultService>();
    private readonly IEncryptionService _encryption = Substitute.For<IEncryptionService>();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly MailVaultPasswordTestService _sut;
    private ServerTask? _queued;

    public MailVaultPasswordTestServiceTests()
    {
        // A recognisable "encryption" whose output never contains its input, so a clear value in the stored env shows.
        _encryption.EncryptValue(Arg.Any<string>()).Returns(call => EncryptedMarker + Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes(call.Arg<string>())).Replace("=", string.Empty, StringComparison.Ordinal));
        _repo.GetAccountAsync(9, Arg.Any<CancellationToken>())
            .Returns(new MailAccount { Id = 9, Email = Address, MailDomain = new MailDomain { ServerId = 3, Name = "sonytumen.com" } });
        _repo.GetStateAsync(3, Arg.Any<CancellationToken>())
            .Returns(new MailState { HelperVersion = MailVaultPasswordTestService.MinimumHelperVersion });
        _repo.AddTaskAsync(Arg.Do<ServerTask>(task => _queued = task), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        _servers.FindServerAsync(3, Arg.Any<CancellationToken>())
            .Returns(new Server { Name = "vps", Hostname = "vps", MailSetupAvailable = true });
        _vaults.GetVaultDetailAsync(4, Arg.Any<CancellationToken>()).Returns(new VaultDetailDto
        {
            Id = 4,
            Name = "wordmorrow.prod",
            Secrets = [new VaultSecretDto { Id = 31, Key = "SMTP_PASSWORD" }, new VaultSecretDto { Id = 32, Key = "SHORT" }]
        });
        _vaults.RevealSecretValueAsync(4, 31, Arg.Any<CancellationToken>()).Returns(VaultValue);
        _vaults.RevealSecretValueAsync(4, 32, Arg.Any<CancellationToken>()).Returns("short");
        _sut = new MailVaultPasswordTestService(_repo, _servers, _tasks, _vaults, _encryption, _audit);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TestMailAccountVaultPasswordRequest Request(int vaultId = 4, string key = "SMTP_PASSWORD") =>
        new() { VaultId = vaultId, VaultKey = key };

    [Fact]
    public async Task VaultValue_GoesToTheEncryptedTaskEnvironmentOnly_AndTheAnswerIsTheTaskId()
    {
        string? encryptedInput = null;
        _encryption.EncryptValue(Arg.Do<string>(value => encryptedInput = value));

        var answer = await _sut.TestAsync(3, 9, Request(), Ct);

        Assert.NotNull(_queued);
        Assert.Equal(OperationKind.MailAuthTest, _queued!.Operation);
        Assert.Equal(Address, _queued.Command);
        Assert.Equal(3, _queued.ServerId);
        Assert.Equal(MailTaskNames.VaultPasswordTestPrefix + Address, _queued.Name);
        Assert.StartsWith(EncryptedMarker, _queued.EnvironmentVariables, StringComparison.Ordinal);
        Assert.DoesNotContain(VaultValue, _queued.EnvironmentVariables, StringComparison.Ordinal);
        Assert.DoesNotContain(VaultValue, _queued.Command, StringComparison.Ordinal);
        Assert.DoesNotContain(VaultValue, _queued.Name, StringComparison.Ordinal);
        var env = JsonSerializer.Deserialize<Dictionary<string, string>>(encryptedInput!)!;
        Assert.Equal(VaultValue, env[MailSetupEnv.AccountPassword]);
        Assert.Single(env);

        Assert.Equal(_queued.Id, answer.TaskId);
        Assert.DoesNotContain(VaultValue, JsonSerializer.Serialize(answer), StringComparison.Ordinal);
        await _tasks.Received(1).NotifyTaskQueuedAsync(_queued, ct: Ct);
        await _audit.Received(1).LogAsync("MailVaultPasswordTest", "Mail", 3, $"{Address} (SMTP_PASSWORD)", Ct);
        await _audit.DidNotReceive().LogAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int?>(),
            Arg.Is<string?>(details => details != null && details.Contains(VaultValue)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownAccount_IsNotFound_AndNothingIsReadOrQueued()
    {
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.TestAsync(3, 77, Request(), Ct));

        await AssertNothingReadOrQueuedAsync();
    }

    [Fact]
    public async Task AccountOfAnotherServer_IsNotFound_AndNothingIsReadOrQueued()
    {
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.TestAsync(5, 9, Request(), Ct));

        await AssertNothingReadOrQueuedAsync();
    }

    [Fact]
    public async Task UnknownVault_IsNotFound_AndNothingIsQueued()
    {
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.TestAsync(3, 9, Request(vaultId: 8), Ct));

        await _vaults.DidNotReceive().RevealSecretValueAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().AddTaskAsync(Arg.Any<ServerTask>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task KeyTheVaultDoesNotHold_IsNotFound_AndNothingIsQueued()
    {
        var ex = await Assert.ThrowsAsync<NotFoundException>(() => _sut.TestAsync(3, 9, Request(key: "API_TOKEN"), Ct));

        Assert.Contains("API_TOKEN", ex.Message, StringComparison.Ordinal);
        await _vaults.DidNotReceive().RevealSecretValueAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().AddTaskAsync(Arg.Any<ServerTask>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ValueThatIsNotAMailboxPassword_IsABadRequest_WithoutTheValueInTheMessage()
    {
        var ex = await Assert.ThrowsAsync<BadRequestException>(() => _sut.TestAsync(3, 9, Request(key: "SHORT"), Ct));

        Assert.DoesNotContain("short", ex.Message, StringComparison.Ordinal);
        Assert.Contains("SHORT", ex.Message, StringComparison.Ordinal);
        await _repo.DidNotReceive().AddTaskAsync(Arg.Any<ServerTask>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HelperOlderThanSeven_IsABadRequest_AndNothingIsReadOrQueued()
    {
        _repo.GetStateAsync(3, Arg.Any<CancellationToken>())
            .Returns(new MailState { HelperVersion = MailVaultPasswordTestService.MinimumHelperVersion - 1 });

        var ex = await Assert.ThrowsAsync<BadRequestException>(() => _sut.TestAsync(3, 9, Request(), Ct));

        Assert.Contains("cannot test a password", ex.Message, StringComparison.Ordinal);
        await AssertNothingReadOrQueuedAsync();
    }

    [Fact]
    public async Task ServerWithoutMailManagement_IsABadRequest_AndNothingIsReadOrQueued()
    {
        _servers.FindServerAsync(3, Arg.Any<CancellationToken>())
            .Returns(new Server { Name = "vps", Hostname = "vps", MailSetupAvailable = false });

        await Assert.ThrowsAsync<BadRequestException>(() => _sut.TestAsync(3, 9, Request(), Ct));

        await AssertNothingReadOrQueuedAsync();
    }

    [Fact]
    public async Task BlankKey_IsABadRequest_AndNothingIsReadOrQueued()
    {
        await Assert.ThrowsAsync<BadRequestException>(() => _sut.TestAsync(3, 9, Request(key: "  "), Ct));

        await AssertNothingReadOrQueuedAsync();
    }

    private async Task AssertNothingReadOrQueuedAsync()
    {
        await _vaults.DidNotReceive().RevealSecretValueAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().AddTaskAsync(Arg.Any<ServerTask>(), Arg.Any<CancellationToken>());
    }
}

/// <summary>Recette R-33: the test endpoint takes the same two rights as the password change into a vault (writing the
/// server and writing the vault); a refusal of either reads and queues nothing, and the answer is not cached.</summary>
public sealed class MailVaultPasswordTestControllerTests
{
    private readonly IMailVaultPasswordTestService _service = Substitute.For<IMailVaultPasswordTestService>();
    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();
    private readonly MailVaultPasswordTestController _sut;

    public MailVaultPasswordTestControllerTests()
    {
        _sut = new MailVaultPasswordTestController(_service, _authz)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "operator")], "test")) }
            }
        };
        _service.TestAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<TestMailAccountVaultPasswordRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MailTaskQueuedDto { TaskId = 512 });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void Allow(bool server, bool vault)
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Server, 3, Permission.Write, Arg.Any<CancellationToken>()).Returns(server);
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Vault, 4, Permission.Write, Arg.Any<CancellationToken>()).Returns(vault);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CallerMissingEitherRight_IsForbidden_AndNothingIsTested(bool server, bool vault)
    {
        Allow(server, vault);

        var result = await _sut.Test(3, 9, new TestMailAccountVaultPasswordRequest { VaultId = 4 }, Ct);

        Assert.IsType<ForbidResult>(result.Result);
        await _service.DidNotReceive().TestAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<TestMailAccountVaultPasswordRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CallerWhoWritesBoth_GetsTheTaskId_NotCached()
    {
        Allow(true, true);

        var result = await _sut.Test(3, 9, new TestMailAccountVaultPasswordRequest { VaultId = 4 }, Ct);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(512, Assert.IsType<MailTaskQueuedDto>(ok.Value).TaskId);
        Assert.Equal("no-store", _sut.Response.Headers.CacheControl.ToString());
    }
}
