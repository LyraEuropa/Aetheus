// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http;
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Bunit;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>2026-11-27 (L9, no SSH): the logs of a container are read by an agent task. The panel used to show
/// the answer of the request ("Log retrieval task queued.") and never the log itself; it now waits for the task's
/// output and shows it, and only for the container it is open for.</summary>
public sealed class DockerContainerLogsPanelTests : BunitContext
{
    private const string ContainerId = "abcdef1234567890";
    private readonly BunitTestHelper.TestHandler _handler;

    public DockerContainerLogsPanelTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetRawResponse(HttpMethod.Post, "docker/containers/logs", "Log retrieval task queued.", "text/plain");
    }

    private IRenderedComponent<DockerContainersTab> RenderTab() =>
        Render<DockerContainersTab>(p => p
            .Add(x => x.Server, new ServerDetailDto
            {
                Id = 10,
                Name = "docker-server",
                Hostname = "10.0.0.1",
                Type = ServerType.Docker,
                Status = ServerStatus.Online,
                Tags = [],
                Services = [],
                Docker = new DockerDataDto
                {
                    Containers =
                    [
                        new DockerContainerDto
                        {
                            ContainerId = ContainerId,
                            Name = "wordmorrow-back",
                            Image = "img:1",
                            State = "running",
                            Status = "Up",
                            SecurityInspected = true
                        }
                    ]
                }
            })
            .Add(x => x.ServerId, 10)
            .Add(x => x.InitialLoaded, true));

    private async Task<IRenderedComponent<DockerContainersTab>> OpenLogsAsync()
    {
        var cut = RenderTab();
        var item = cut.FindMenuItem("ViewLogs");
        Assert.NotNull(item);
        await item.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        await _handler.WhenRequestedAsync(r => r.Method == "POST" && r.Url.Contains("docker/containers/logs", StringComparison.Ordinal), 1, "logs read");
        return cut;
    }

    [Fact]
    public async Task OpeningTheLogs_WaitsForTheTask_InsteadOfShowingTheQueuedAnswer()
    {
        var cut = await OpenLogsAsync();

        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".action-veil-placeholder")));
        Assert.DoesNotContain("Log retrieval task queued.", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".docker-logs"));
    }

    [Fact]
    public async Task TheLogTaskOutput_IsShownInThePanel()
    {
        var cut = await OpenLogsAsync();

        cut.Instance.HandleTaskOutput(ServerTaskNames.DockerLogsPrefix + ContainerId[..12], "Now listening on: http://[::]:8080");

        cut.WaitForAssertion(() => Assert.Contains("Now listening on: http://[::]:8080", cut.Find(".docker-logs").TextContent, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheLogsOfAnotherContainer_AreNotShown()
    {
        var cut = await OpenLogsAsync();

        cut.Instance.HandleTaskOutput(ServerTaskNames.DockerLogsPrefix + "0123456789ab", "someone else's log");

        Assert.DoesNotContain("someone else's log", cut.Markup, StringComparison.Ordinal);
        Assert.NotNull(cut.Find(".action-veil-placeholder"));
    }
}
