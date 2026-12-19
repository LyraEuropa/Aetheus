// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Releases;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components.Sections;
using ServersPage = Aetheus.Front.Components.Servers.Servers;

namespace Aetheus.Front.Tests.Pages;

/// <summary>
/// Header actions drawn icon-only (compact header, or a non-admin sync button) are named by an explicit
/// <c>aria-label</c> from the page's own localized resource, never by a bare <c>title</c>. The test double of
/// the localizer returns the resource key.
/// </summary>
public sealed class PageHeaderActionNameOmissionsTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public PageHeaderActionNameOmissionsTests()
    {
        _handler = BunitTestHelper.RegisterServices(this, isAdmin: true);
    }

    [Fact]
    public void Servers_AddAgentAction_HasAnAccessibleName()
    {
        _handler.SetJsonResponse(HttpMethod.Get, "api/servers", new PaginatedResult<ServerDto> { Items = [], TotalCount = 0 });
        var cut = Render<ServersPage>();
        var button = cut.Find(".omni-page-header__actions > .omni-button");
        Assert.Equal("AddAgent", button.GetAttribute("aria-label"));
    }

    [Fact]
    public void ReleasesList_NonAdminSyncAction_HasAnAccessibleName()
    {
        // BunitTestHelper's non-admin user cannot administer the project, so the plain icon-only sync button is drawn.
        var handler = BunitTestHelper.RegisterServices(this, isAdmin: false);
        handler.SetPaginatedJsonResponse("api/git/repos", Array.Empty<GitLightRepoDto>());
        handler.SetJsonResponse("api/releases/filter-values", new ReleaseFilterValuesDto());
        handler.SetJsonResponse(HttpMethod.Get, "api/releases?", new PaginatedResult<ReleaseDto> { Items = [], TotalCount = 0 });
        var host = Render(builder =>
        {
            builder.OpenComponent<SectionOutlet>(0);
            builder.AddAttribute(1, nameof(SectionOutlet.SectionName), PageHeaderActions.SectionName);
            builder.CloseComponent();
            builder.OpenComponent<ReleasesList>(2);
            builder.AddAttribute(3, nameof(ReleasesList.ProjectId), 1);
            builder.CloseComponent();
        });
        var button = host.Find("button.omni-button[aria-label='SyncReleases']");
        Assert.Equal("SyncReleases", button.GetAttribute("title"));
        Assert.Empty(button.TextContent.Trim());
    }
}
