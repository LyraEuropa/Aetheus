// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Reflection;
using Aetheus.Front.Components.Projects.ProjectDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Projects;

public class ProjectExternalRepoSectionTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectExternalRepoSectionTests() => _handler = BunitTestHelper.RegisterServices(this);

    [Fact]
    public void NotAttached_ShowsAttachForm()
    {
        _handler.SetResponse("api/external-repos/project/1", HttpStatusCode.NotFound);

        var cut = Render<ProjectExternalRepoSection>(p => p.Add(c => c.ProjectId, 1));

        cut.WaitForState(() => cut.Markup.Contains("OwnerOrGroup"));
        Assert.Contains("Attach", cut.Markup);
    }

    // ORG25-8: the button flowed after the last words of the hints instead of standing on its own row.
    [Fact]
    public void AttachButton_StandsOnItsOwnRow_UnderTheHints()
    {
        _handler.SetResponse("api/external-repos/project/1", HttpStatusCode.NotFound);

        var cut = Render<ProjectExternalRepoSection>(p => p.Add(c => c.ProjectId, 1));

        cut.WaitForState(() => cut.Markup.Contains("OwnerOrGroup"));
        Assert.Contains("lyra-stack--horizontal", cut.Find("button[type=submit]").ParentElement!.ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public void NoContent_ShowsAttachForm_AndTheSameProjectIsReadOnce()
    {
        // An absent external repository returns 204; re-rendering the same project does not repeat
        // the request.
        _handler.SetResponse("api/external-repos/project/1", HttpStatusCode.NoContent);

        var cut = Render<ProjectExternalRepoSection>(p => p.Add(c => c.ProjectId, 1));
        cut.WaitForState(() => cut.Markup.Contains("OwnerOrGroup"));
        cut.Render(p => p.Add(c => c.ProjectId, 1));

        Assert.Single(_handler.Requests, request => request.Url.EndsWith("api/external-repos/project/1", StringComparison.Ordinal));
    }

    [Fact]
    public void Attached_ShowsMirrorStatus()
    {
        _handler.SetJsonResponse("api/external-repos/project/1", new ExternalRepoDto
        {
            ProjectId = 1,
            ProviderType = GitProviderType.GitHub,
            OwnerOrGroup = "acme",
            RepositoryName = "demo",
            MirrorStatus = GitMirrorStatus.Ready
        });

        // Sync now sits in the project header (R-109), so the section is rendered next to the header outlet.
        var cut = this.RenderWithPageHeader<ProjectExternalRepoSection>(p => p.Add(c => c.ProjectId, 1));

        cut.WaitForState(() => cut.Markup.Contains("acme"));
        Assert.Contains("Enum_GitMirrorStatus_Ready", cut.Markup);
        Assert.Contains("SyncNow", cut.Find(".test-outlet").TextContent);
    }

    /// <summary>DET-29: the mirror's folder that stayed on the server is said when the repository is detached.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Detach_SaysTheFolderThatStays(bool stays)
    {
        BunitTestHelper.UseImmediateDialogs(this);
        ((ImmediateDialogService)Services.GetRequiredService<LyraDialogService>()).ConfirmResult = true;
        _handler.SetJsonResponse(HttpMethod.Get, "api/external-repos/project/1", new ExternalRepoDto { ProjectId = 1, OwnerOrGroup = "acme", RepositoryName = "demo", Slug = "demo" });
        if (stays) _handler.SetJsonResponse(HttpMethod.Delete, "api/external-repos/project/1", new RepositoryRemovalDto { Warning = "1/demo.git" });
        else _handler.SetResponse(HttpMethod.Delete, "api/external-repos/project/1", HttpStatusCode.NoContent);
        var cut = Render<ProjectExternalRepoSection>(p => p.Add(c => c.ProjectId, 1));
        cut.WaitForState(() => cut.Markup.Contains("acme", StringComparison.Ordinal));

        var detach = typeof(ProjectExternalRepoSection).GetMethod("DetachAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await cut.InvokeAsync(() => (Task)detach.Invoke(cut.Instance, [])!);

        cut.WaitForState(() => cut.Markup.Contains("OwnerOrGroup", StringComparison.Ordinal));
        Assert.Equal(stays, Services.Toasts().Any(toast =>
            toast.Severity == LyraSeverity.Warning && toast.Detail!.StartsWith("RepositoryFolderLeftOnDisk", StringComparison.Ordinal)));
    }

    [Fact]
    public void R534_AnAdditionalSource_SaysItsRole_AndTheYamlAPipelineWrites()
    {
        _handler.SetJsonResponse("api/external-repos/project/1", new ExternalRepoDto
        {
            ProjectId = 1,
            ProviderType = GitProviderType.GitHub,
            OwnerOrGroup = "acme",
            RepositoryName = "demo",
            MirrorStatus = GitMirrorStatus.Ready,
            Slug = "demo-public",
            DefaultBranch = "main",
            IsProjectSource = false
        });

        var cut = Render<ProjectExternalRepoSection>(p => p.Add(c => c.ProjectId, 1));

        cut.WaitForState(() => cut.Markup.Contains("acme"));
        Assert.Contains("ExternalRepoRoleAdditionalSource", cut.Markup);
        Assert.Contains("repository: demo-public", cut.Find("pre").TextContent);
        Assert.Contains("branch: main", cut.Find("pre").TextContent);
        // The hint of a project source (the project clones the mirror) is not the one shown here.
        Assert.DoesNotContain("ExternalRepoCloneHint", cut.Markup);
    }

    [Fact]
    public void R534_TheProjectsOwnExternalSource_KeepsItsCard_WithoutThePipelineYaml()
    {
        _handler.SetJsonResponse("api/external-repos/project/1", new ExternalRepoDto
        {
            ProjectId = 1,
            ProviderType = GitProviderType.GitHub,
            OwnerOrGroup = "acme",
            RepositoryName = "demo",
            MirrorStatus = GitMirrorStatus.Ready,
            Slug = "demo",
            IsProjectSource = true
        });

        var cut = Render<ProjectExternalRepoSection>(p => p.Add(c => c.ProjectId, 1));

        cut.WaitForState(() => cut.Markup.Contains("acme"));
        Assert.Contains("ExternalRepoRoleProjectSource", cut.Markup);
        Assert.Contains("ExternalRepoCloneHint", cut.Markup);
        Assert.Empty(cut.FindAll("pre"));
    }
}
