// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http;
using Aetheus.Front.Components.AiTasks;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components;
using AppBackupsPage = Aetheus.Front.Components.AppBackups.Backups;
using ProjectsPage = Aetheus.Front.Components.Projects.Projects;

namespace Aetheus.Front.Tests.Pages;

/// <summary>
/// In LE's compact page header the lone action of a header gives up its visible label (app.css) and is drawn
/// icon-only, so the page itself must name the button: LyraIcon is aria-hidden, and a button named by its
/// content alone would have no accessible name. The test double of the localizer returns the resource key.
/// </summary>
public sealed class PageHeaderActionNameTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public PageHeaderActionNameTests()
    {
        _handler = BunitTestHelper.RegisterServices(this, isAdmin: true);
    }

    private static void AssertCreateActionIsNamed<T>(IRenderedComponent<T> cut) where T : IComponent
    {
        var button = cut.Find(".lyra-page-header__actions > .lyra-button");
        Assert.Equal("Create", button.GetAttribute("aria-label"));
        Assert.Equal("Create", button.GetAttribute("title"));
    }

    [Fact]
    public void Dashboards_CreateAction_HasAnAccessibleName()
    {
        _handler.SetJsonResponse("api/dashboards", new List<DashboardDto>());
        AssertCreateActionIsNamed(Render<Dashboards>());
    }

    [Fact]
    public void Projects_CreateAction_HasAnAccessibleName()
    {
        _handler.SetJsonResponse("api/projects", new PaginatedResult<ProjectDto> { Items = [], TotalCount = 0 });
        var cut = Render<ProjectsPage>();
        var button = cut.Find(".lyra-page-header__actions > .lyra-button");
        Assert.Equal("Create", button.GetAttribute("aria-label"));
    }

    [Fact]
    public void AiTasks_CreateAction_HasAnAccessibleName()
    {
        _handler.SetJsonResponse("api/ai/consumption", new AiConsumptionDto());
        _handler.SetJsonResponse("api/ai/profile-options", new List<AiRunnerProfileDto>());
        _handler.SetJsonResponse("api/ai/tasks", new PaginatedResult<AiTaskDefinitionDto> { Items = [], TotalCount = 0 });
        var cut = Render<AiTasks>();
        var button = cut.Find(".lyra-page-header__actions > .lyra-button");
        Assert.Equal("Create", button.GetAttribute("aria-label"));
    }

    [Fact]
    public void Backups_CreateAction_HasAnAccessibleName()
    {
        _handler.SetPaginatedJsonResponse(HttpMethod.Get, "api/backups", Array.Empty<BackupPolicyDto>());
        _handler.SetJsonResponse(HttpMethod.Get, "api/projects", new PaginatedResult<ProjectDto> { Items = [] });
        _handler.SetJsonResponse(HttpMethod.Get, "api/servers", new PaginatedResult<ServerDto> { Items = [] });
        var cut = Render<AppBackupsPage>();
        var button = cut.Find(".lyra-page-header__actions > .lyra-button");
        Assert.Equal("Create", button.GetAttribute("aria-label"));
    }
}
