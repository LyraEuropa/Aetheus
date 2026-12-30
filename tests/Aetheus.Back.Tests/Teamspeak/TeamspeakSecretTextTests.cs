// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Services;
using NSubstitute;

namespace Aetheus.Back.Tests.Teamspeak;

/// <summary>A1206-3: what is removed from a TeamSpeak line, and what is left as TeamSpeak wrote it.</summary>
public sealed class TeamspeakSecretTextTests
{
    [Theory]
    [InlineData("token=zzAbC+/9 token_type=0 token_id1=6", "token=*** token_type=0 token_id1=6")]
    [InlineData("token=zzOne token_type=0|token=zzTwo token_type=1", "token=*** token_type=0|token=*** token_type=1")]
    [InlineData("virtualserver_password=zzHash= virtualserver_maxclients=32", "virtualserver_password=*** virtualserver_maxclients=32")]
    [InlineData("loginname= \"serveradmin\", password= \"zzPass word\"", "loginname= \"serveradmin\", password=***")]
    [InlineData("apikey=zzKey", "apikey=***")]
    [InlineData("ServerAdmin privilege key created\ntoken=zzKey\nend", "ServerAdmin privilege key created\ntoken=***\nend")]
    public void ASecretValue_IsReplaced(string line, string expected) => Assert.Equal(expected, TeamspeakSecretText.Mask(line));

    [Theory]
    [InlineData("")]
    [InlineData("error id=0 msg=ok")]
    [InlineData("virtualserver_password virtualserver_maxclients=32 virtualserver_flag_password=")]
    [InlineData("token_type=0 token_id1=6")]
    public void ALineWithoutASecret_IsUnchanged(string line) => Assert.Equal(line, TeamspeakSecretText.Mask(line));

    [Fact]
    public void AGenericServerQueryWithASecret_IsSealed_AndAnOrdinaryOneIsNot()
    {
        var encryption = Substitute.For<IEncryptionService>();
        encryption.EncryptValue(Arg.Any<string>()).Returns("sealed");

        Assert.Equal(new SealedOperationTarget(TeamspeakQueryCommands.RedactedRaw, "sealed", "tokendelete"),
            SealedOperationTarget.Of(encryption, OperationKind.TeamspeakServerQuery, "tokendelete token=zzKey"));
        Assert.Equal(new SealedOperationTarget(TeamspeakQueryCommands.RedactedRaw, "sealed", "serversnapshotdeploy"),
            SealedOperationTarget.Of(encryption, OperationKind.TeamspeakServerQuery, "serversnapshotdeploy zzBlob"));
        Assert.Equal(new SealedOperationTarget("serverinfo", "{}", "serverinfo"),
            SealedOperationTarget.Of(encryption, OperationKind.TeamspeakServerQuery, "serverinfo"));
        Assert.Equal(new SealedOperationTarget("web", "{}", "web"),
            SealedOperationTarget.Of(encryption, OperationKind.DockerRestartContainer, "web"));
        encryption.Received(1).EncryptValue(Arg.Is<string>(json => json.Contains("TEAMSPEAK_QUERY_CMD") && json.Contains("zzKey")));
    }

    [Theory]
    [InlineData(" serversnapshotdeploy zzBlob", "serversnapshotdeploy")]
    [InlineData("   ServerSnapshotDeploy zzBlob", "ServerSnapshotDeploy")]
    [InlineData("\u00a0serversnapshotdeploy zzBlob", "serversnapshotdeploy")]
    [InlineData(" tokendelete token=zzBlob", "tokendelete")]
    public void SpacesBeforeASecretCommand_DoNotKeepItInClear(string target, string audited)
    {
        var encryption = Substitute.For<IEncryptionService>();
        encryption.EncryptValue(Arg.Any<string>()).Returns("sealed");

        Assert.Equal(new SealedOperationTarget(TeamspeakQueryCommands.RedactedRaw, "sealed", audited),
            SealedOperationTarget.Of(encryption, OperationKind.TeamspeakServerQuery, target));
    }
}
