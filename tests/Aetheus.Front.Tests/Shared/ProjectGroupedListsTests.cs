// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Resources;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// O-11: the global lists of variable libraries, vaults, releases and environments group their rows by
/// project, as the Supervision does: one group per project named after it, the rows of no project in one
/// "No project" group, and the server asked for whole groups in a row (<c>groupBy=ProjectName</c>). A list
/// scoped to one project is not grouped.
/// </summary>
public class ProjectGroupedListsTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectGroupedListsTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
    }

    [Fact]
    public void VariableLibraries_GlobalList_GroupsRowsByProject()
    {
        _handler.SetJsonResponse("api/variable-libraries", new PaginatedResult<VariableLibraryDto>
        {
            Items =
            [
                new VariableLibraryDto { Id = 1, Name = "lib-shared", Description = "d" },
                new VariableLibraryDto { Id = 2, Name = "lib-a1", Description = "d", ProjectId = 10, ProjectName = "Alpha" },
                new VariableLibraryDto { Id = 3, Name = "lib-b1", Description = "d", ProjectId = 20, ProjectName = "Beta" },
                new VariableLibraryDto { Id = 4, Name = "lib-a2", Description = "d", ProjectId = 10, ProjectName = "Alpha" }
            ],
            TotalCount = 4
        });

        var cut = Render<VariableLibrariesList>();

        AssertGroupedByProject(cut, "lib-a2");
        AssertAskedGrouped("api/variable-libraries?");
    }

    [Fact]
    public void VariableLibraries_ProjectScope_IsNotGrouped()
    {
        _handler.SetJsonResponse("api/variable-libraries", new PaginatedResult<VariableLibraryDto>
        {
            Items = [new VariableLibraryDto { Id = 2, Name = "lib-a1", Description = "d", ProjectId = 10, ProjectName = "Alpha" }],
            TotalCount = 1
        });

        var cut = Render<VariableLibrariesList>(p => p.Add(x => x.ProjectId, 10));

        AssertNotGrouped(cut, "lib-a1", "api/variable-libraries?");
    }

    [Fact]
    public void Vaults_GlobalList_GroupsRowsByProject()
    {
        _handler.SetJsonResponse("api/vaults", new PaginatedResult<VaultDto>
        {
            Items =
            [
                new VaultDto { Id = 1, Name = "vault-shared", Description = "d" },
                new VaultDto { Id = 2, Name = "vault-a1", Description = "d", ProjectId = 10, ProjectName = "Alpha" },
                new VaultDto { Id = 3, Name = "vault-b1", Description = "d", ProjectId = 20, ProjectName = "Beta" },
                new VaultDto { Id = 4, Name = "vault-a2", Description = "d", ProjectId = 10, ProjectName = "Alpha" }
            ],
            TotalCount = 4
        });

        var cut = Render<VaultsList>();

        AssertGroupedByProject(cut, "vault-a2");
        AssertAskedGrouped("api/vaults?");
    }

    [Fact]
    public void Vaults_ProjectScope_IsNotGrouped()
    {
        _handler.SetJsonResponse("api/vaults", new PaginatedResult<VaultDto>
        {
            Items = [new VaultDto { Id = 2, Name = "vault-a1", Description = "d", ProjectId = 10, ProjectName = "Alpha" }],
            TotalCount = 1
        });

        var cut = Render<VaultsList>(p => p.Add(x => x.ProjectId, 10));

        AssertNotGrouped(cut, "vault-a1", "api/vaults?");
    }

    [Fact]
    public void Environments_GlobalList_GroupsRowsByProject()
    {
        _handler.SetJsonResponse("api/environments", new PaginatedResult<EnvironmentDto>
        {
            Items =
            [
                new EnvironmentDto { Id = 1, Name = "env-shared", Type = EnvironmentType.Production },
                new EnvironmentDto { Id = 2, Name = "env-a1", Type = EnvironmentType.Staging, ProjectId = 10, ProjectName = "Alpha" },
                new EnvironmentDto { Id = 3, Name = "env-b1", Type = EnvironmentType.Staging, ProjectId = 20, ProjectName = "Beta" },
                new EnvironmentDto { Id = 4, Name = "env-a2", Type = EnvironmentType.Production, ProjectId = 10, ProjectName = "Alpha" }
            ],
            TotalCount = 4
        });

        var cut = Render<EnvironmentsList>();

        AssertGroupedByProject(cut, "env-a2");
        AssertAskedGrouped("api/environments?");
    }

    [Fact]
    public void Environments_ProjectScope_IsNotGrouped()
    {
        _handler.SetJsonResponse("api/environments", new PaginatedResult<EnvironmentDto>
        {
            Items = [new EnvironmentDto { Id = 2, Name = "env-a1", Type = EnvironmentType.Staging, ProjectId = 10, ProjectName = "Alpha" }],
            TotalCount = 1
        });

        var cut = Render<EnvironmentsList>(p => p.Add(x => x.ProjectId, 10));

        AssertNotGrouped(cut, "env-a1", "api/environments?");
    }

    [Fact]
    public void Releases_GlobalList_GroupsRowsByProject()
    {
        _handler.SetJsonResponse("api/projects", new PaginatedResult<ProjectDto>
        {
            Items = [new ProjectDto { Id = 10, Name = "Alpha", Status = ProjectStatus.Active }],
            TotalCount = 1
        });
        // A release always belongs to a project: the list holds no "No project" group.
        _handler.SetJsonResponse("api/releases", new PaginatedResult<ReleaseDto>
        {
            Items =
            [
                new ReleaseDto { Id = 1, ProjectId = 10, ProjectName = "Alpha", Version = "1.0.0", Status = ReleaseStatus.Published },
                new ReleaseDto { Id = 2, ProjectId = 20, ProjectName = "Beta", Version = "2.0.0", Status = ReleaseStatus.Published },
                new ReleaseDto { Id = 3, ProjectId = 10, ProjectName = "Alpha", Version = "1.1.0", Status = ReleaseStatus.Detected }
            ],
            TotalCount = 3
        });

        var cut = Render<ReleasesList>();

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("tr.omni-data-grid__group").Count));
        var headers = cut.FindAll("tr.omni-data-grid__group").Select(row => row.TextContent.Trim()).ToList();
        Assert.Contains(headers, text => text.Contains("Alpha (2)", StringComparison.Ordinal));
        Assert.Contains(headers, text => text.Contains("Beta (1)", StringComparison.Ordinal));
        AssertAskedGrouped("api/releases?");
    }

    [Fact]
    public void Releases_ProjectScope_IsNotGrouped()
    {
        _handler.SetJsonResponse("api/releases", new PaginatedResult<ReleaseDto>
        {
            Items = [new ReleaseDto { Id = 1, ProjectId = 10, ProjectName = "Alpha", Version = "1.0.0", Status = ReleaseStatus.Published }],
            TotalCount = 1
        });

        var cut = Render<ReleasesList>(p => p.Add(x => x.ProjectId, 10));

        AssertNotGrouped(cut, "1.0.0", "api/releases?");
    }

    [Fact]
    public void GroupLabel_NamesTheRowsWithoutProject()
    {
        var label = ProjectGroups.Label(Services.GetRequiredService<IStringLocalizer<AppStrings>>());

        Assert.Equal("Alpha (2)", label("Alpha", 2));
        Assert.Equal($"{NoProject} (1)", label(null, 1));
        Assert.Equal($"{NoProject} (3)", label("", 3));
    }

    /// <summary>Three groups, the rows of no project first (the grid orders the empty group first), then the projects by name.</summary>
    private void AssertGroupedByProject<TComponent>(IRenderedComponent<TComponent> cut, string lastRow)
        where TComponent : Microsoft.AspNetCore.Components.IComponent
    {
        cut.WaitForAssertion(() =>
        {
            Assert.Contains(lastRow, cut.Markup, StringComparison.Ordinal);
            Assert.Equal(3, cut.FindAll("tr.omni-data-grid__group").Count);
        });
        var headers = cut.FindAll("tr.omni-data-grid__group").Select(row => row.TextContent.Trim()).ToList();
        Assert.Contains($"{NoProject} (1)", headers[0], StringComparison.Ordinal);
        Assert.Contains("Alpha (2)", headers[1], StringComparison.Ordinal);
        Assert.Contains("Beta (1)", headers[2], StringComparison.Ordinal);
        // The band of the active groups lets the reader take the grouping off.
        Assert.NotEmpty(cut.FindAll(".omni-data-grid__group-chip"));
    }

    /// <summary>The group name of the rows without project, as the test host translates it.</summary>
    private string NoProject => Services.GetRequiredService<IStringLocalizer<AppStrings>>()["NoProject"].Value;

    private void AssertAskedGrouped(string listUrl) =>
        Assert.Contains(_handler.RequestsSnapshot(), request =>
            request.Url.Contains(listUrl, StringComparison.Ordinal)
            && request.Url.Contains("groupBy=ProjectName", StringComparison.Ordinal));

    private void AssertNotGrouped<TComponent>(IRenderedComponent<TComponent> cut, string row, string listUrl)
        where TComponent : Microsoft.AspNetCore.Components.IComponent
    {
        cut.WaitForAssertion(() => Assert.Contains(row, cut.Markup, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll("tr.omni-data-grid__group"));
        Assert.DoesNotContain(_handler.RequestsSnapshot(), request =>
            request.Url.Contains(listUrl, StringComparison.Ordinal) && request.Url.Contains("groupBy=", StringComparison.Ordinal));
    }
}
