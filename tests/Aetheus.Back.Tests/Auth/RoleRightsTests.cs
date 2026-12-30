// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Auth;

namespace Aetheus.Back.Tests.Auth;

/// <summary>AET-1: what one set of rights covers of another, scope by scope.</summary>
public class RoleRightsTests
{
    private static RoleRights Level(ResourceType type, int? resourceId, Permission level) =>
        new([new RoleRights.LevelRight(type, resourceId, level)], []);

    private static RoleRights Action(string key, int? resourceId) => new([], [new RoleRights.ActionRight(key, resourceId)]);

    [Theory]
    [InlineData(null, 7, true)]
    [InlineData(7, 7, true)]
    [InlineData(null, null, true)]
    [InlineData(7, 8, false)]
    [InlineData(7, null, false)]
    public void Covers_ComparesTheScope(int? held, int? wanted, bool expected)
    {
        Assert.Equal(expected, Level(ResourceType.Server, held, Permission.Admin).Covers(Level(ResourceType.Server, wanted, Permission.Read)));
        Assert.Equal(expected, Action(PermissionKeys.PipelineRun, held).Covers(Action(PermissionKeys.PipelineRun, wanted)));
    }

    [Theory]
    [InlineData(Permission.Admin, Permission.Write, true)]
    [InlineData(Permission.Write, Permission.Write, true)]
    [InlineData(Permission.Read, Permission.Write, false)]
    public void Covers_ComparesTheLevel(Permission held, Permission wanted, bool expected) =>
        Assert.Equal(expected, Level(ResourceType.Pipeline, 3, held).Covers(Level(ResourceType.Pipeline, 3, wanted)));

    [Fact]
    public void Covers_NeverMixesTypesNorLevelsWithActions()
    {
        Assert.False(Level(ResourceType.Server, null, Permission.Admin).Covers(Level(ResourceType.Project, 1, Permission.Read)));
        Assert.False(Level(ResourceType.Pipeline, null, Permission.Admin).Covers(Action(PermissionKeys.PipelineRun, 1)));
        Assert.False(new RoleRights([], []).Covers(Level(ResourceType.AgentPool, null, Permission.Read)));
    }

    [Fact]
    public void Covers_LeavesOutADockerLevel_WhichAnOrganizationRoleGrantsNothingWith() =>
        Assert.True(new RoleRights([], []).Covers(Level(ResourceType.Docker, null, Permission.Admin)));

    [Fact]
    public void Belonging_CoversWhatAReaderHasByDefault_AndNoWriteNorAdministration()
    {
        Assert.True(RoleRights.Belonging.Covers(RoleRights.OfKeys(PermissionCatalog.DefaultKeysOf(RoleNames.Reader))));
        Assert.True(RoleRights.Belonging.Covers(Level(ResourceType.AgentPool, null, Permission.Read)));
        foreach (var definition in PermissionCatalog.All.Where(definition => !definition.DefaultRoles.Contains(RoleNames.Reader)))
            Assert.False(RoleRights.Belonging.Covers(RoleRights.OfKeys([definition.Key])), definition.Key);
    }

    [Fact]
    public void OfKeys_ReadsALevelKeyAsItsLevelAndKeepsAnUnknownKeyHeldByNobody()
    {
        var rights = RoleRights.OfKeys([PermissionKeys.ServerEdit, PermissionKeys.PipelineRun, PermissionKeys.PipelineRun]);

        Assert.Equal(new RoleRights.LevelRight(ResourceType.Server, null, Permission.Write), Assert.Single(rights.Levels));
        Assert.Equal(new RoleRights.ActionRight(PermissionKeys.PipelineRun, null), Assert.Single(rights.Actions));
        Assert.False(RoleRights.OfKeys(PermissionCatalog.All.Select(definition => definition.Key)).Covers(RoleRights.OfKeys(["zz.unknown"])));
    }
}
