// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using NSubstitute;

namespace Aetheus.Back.Tests.Tasks;

/// <summary>A1206-2, A1206-3: which task logs can hold a secret, and what reading each takes.</summary>
public sealed class TaskLogSecrecyTests
{
    private static readonly ClaimsPrincipal User = new(new ClaimsIdentity("test"));
    private readonly ITaskRepository _repo = Substitute.For<ITaskRepository>();
    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();

    public enum Needs { ServerRead, EnvironmentKey, ServerWrite, ServerAdmin }

    [Theory]
    [InlineData(OperationKind.None, "Docker inspect - abcdef123456", "docker inspect abcdef123456", Needs.EnvironmentKey)]
    [InlineData(OperationKind.None, "Docker env - abcdef123456", "docker inspect --format='{{json .Config.Env}}' abcdef123456", Needs.EnvironmentKey)]
    [InlineData(OperationKind.None, "Docker compose file - web", "docker compose -p web config", Needs.EnvironmentKey)]
    [InlineData(OperationKind.None, "a task queued by hand", "docker inspect web", Needs.EnvironmentKey)]
    [InlineData(OperationKind.None, "a task queued by hand", "docker-compose -f a.yml config", Needs.EnvironmentKey)]
    [InlineData(OperationKind.DockerExecScript, "Docker exec - abcdef123456", "abcdef123456", Needs.ServerAdmin)]
    [InlineData(OperationKind.None, "Docker exec - abcdef123456", "docker exec abcdef123456 env", Needs.ServerAdmin)]
    [InlineData(OperationKind.TeamspeakServerQuery, "TeamSpeak - tokenlist", "tokenlist", Needs.ServerAdmin)]
    [InlineData(OperationKind.TeamspeakServerQuery, "TeamSpeak - tokendelete", "(redacted - sensitive ServerQuery)", Needs.ServerAdmin)]
    [InlineData(OperationKind.None, "TeamSpeak - tokenlist", "printf tokenlist", Needs.ServerAdmin)]
    [InlineData(OperationKind.TeamspeakServerQuery, "renamed", "tokenadd tokentype=0", Needs.ServerAdmin)]
    [InlineData(OperationKind.TeamspeakServerQuery, "renamed", "apikeyadd scope=manage", Needs.ServerAdmin)]
    [InlineData(OperationKind.TeamspeakServerQuery, "TeamSpeak - snapshot", "serversnapshotcreate", Needs.ServerWrite)]
    [InlineData(OperationKind.TeamspeakServerQuery, "TeamSpeak - serverinfo", "serverinfo", Needs.ServerRead)]
    [InlineData(OperationKind.TeamspeakServerQuery, "TeamSpeak - edit server", "(redacted - sensitive ServerQuery)", Needs.ServerRead)]
    [InlineData(OperationKind.TeamspeakGetLogs, "TeamSpeak - logs", "/opt/teamspeak3-server_linux_amd64", Needs.ServerRead)]
    [InlineData(OperationKind.None, "Docker logs - abcdef123456", "docker logs --tail 100 abcdef123456", Needs.ServerRead)]
    [InlineData(OperationKind.None, "Docker ls - abcdef123456", "docker exec abcdef123456 ls -la -- /", Needs.ServerRead)]
    [InlineData(OperationKind.DockerRestartContainer, "Docker Restart - abcdef123456", "abcdef123456", Needs.ServerRead)]
    public async Task EachLog_IsReadWithExactlyWhatItNeeds(OperationKind operation, string name, string command, Needs needs)
    {
        _repo.FindTaskAsync(7, Arg.Any<CancellationToken>())
            .Returns(new ServerTask { Id = 7, ServerId = 3, Operation = operation, Name = name, Command = command });

        foreach (var held in Enum.GetValues<Needs>())
        {
            Hold(held);
            // Server Admin includes Server Write; the environment key is separate from both.
            var expected = needs == Needs.ServerRead || held == needs || (needs == Needs.ServerWrite && held == Needs.ServerAdmin);
            Assert.True(expected == await new TaskLogGuard(_repo, _authz).CanReadAsync(User, 7, TestContext.Current.CancellationToken),
                $"'{name}' ({command}) read with {held}");
        }
    }

    /// <summary>A sealed raw command left nothing readable in its task, whose name is free: only an administrator reads
    /// its log, whatever the command was.</summary>
    [Theory]
    [InlineData("tokendelete token=zzKey")]
    [InlineData("serversnapshotdeploy zzBlob")]
    [InlineData("apikeyadd scope=manage apikey=zzKey")]
    [InlineData("serveredit virtualserver_password=zzPass")]
    public async Task ASealedRawCommand_KeepsItsLogForTheAdministrators(string target)
    {
        var encryption = Substitute.For<IEncryptionService>();
        encryption.EncryptValue(Arg.Any<string>()).Returns("sealed");
        var stored = SealedOperationTarget.Of(encryption, OperationKind.TeamspeakServerQuery, target);
        Assert.Equal("sealed", stored.EnvironmentVariables);

        await EachLog_IsReadWithExactlyWhatItNeeds(OperationKind.TeamspeakServerQuery, "a free name", stored.Command, Needs.ServerAdmin);
    }

    [Fact]
    public async Task TheLogOfAPipelineTask_FollowsItsRun()
    {
        _repo.FindTaskAsync(7, Arg.Any<CancellationToken>())
            .Returns(new ServerTask { Id = 7, ServerId = 3, PipelineRunId = 12, Name = "Build", Command = "docker inspect web" });

        Assert.True(await new TaskLogGuard(_repo, _authz).CanReadAsync(User, 7, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnUnknownTask_IsNotReadable()
    {
        Hold(Needs.ServerAdmin);

        Assert.False(await new TaskLogGuard(_repo, _authz).CanReadAsync(User, 404, TestContext.Current.CancellationToken));
    }

    private void Hold(Needs held)
    {
        _authz.HasPermissionAsync(User, PermissionKeys.ServerDockerContainerEnvView, 3, Arg.Any<CancellationToken>()).Returns(held == Needs.EnvironmentKey);
        _authz.HasPermissionAsync(User, ResourceType.Server, 3, Permission.Write, Arg.Any<CancellationToken>()).Returns(held is Needs.ServerWrite or Needs.ServerAdmin);
        _authz.HasPermissionAsync(User, ResourceType.Server, 3, Permission.Admin, Arg.Any<CancellationToken>()).Returns(held == Needs.ServerAdmin);
    }
}
