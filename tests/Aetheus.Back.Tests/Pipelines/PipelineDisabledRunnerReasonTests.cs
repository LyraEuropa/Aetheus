// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// "No online pipeline runner" names the matching servers whose runner gate is off, and who turned it off: the
/// query (same selector, organization and OS rules as the candidate set), the wording, and the stage dispatch path.
/// </summary>
public sealed class PipelineDisabledRunnerReasonTests : IDisposable
{
    private const int OrganizationId = 10;
    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<DisabledRunnerCandidate[]> FindAsync(string? agent = null, OsType os = OsType.Unknown) =>
        new PipelineServerResolver(_db).FindDisabledRunnerCandidatesAsync(null, null, agent, os, OrganizationId, null, Ct);

    private async Task SeedAsync()
    {
        _db.Servers.AddRange(
            new Server { Id = 1, Name = "WORKSTATION-01", Hostname = "a", OrganizationId = OrganizationId, OsType = OsType.Windows, PipelineRunnerEnabled = false, PipelineRunnerAutoDisabled = true },
            new Server { Id = 2, Name = "linux-admin-off", Hostname = "b", OrganizationId = OrganizationId, OsType = OsType.Linux, PipelineRunnerEnabled = false, Tags = "[\"builders\"]" },
            new Server { Id = 3, Name = "linux-runner", Hostname = "c", OrganizationId = OrganizationId, OsType = OsType.Linux, PipelineRunnerEnabled = true },
            new Server { Id = 4, Name = "foreign-off", Hostname = "d", OrganizationId = 20, OsType = OsType.Windows, PipelineRunnerEnabled = false, PipelineRunnerAutoDisabled = true });
        await _db.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task Reader_ListsOnlyDisabledServersOfTheOrganization_WithWhoDisabledThem()
    {
        await SeedAsync();

        var disabled = await FindAsync();

        Assert.Equal(
            [new DisabledRunnerCandidate(1, "WORKSTATION-01", true), new DisabledRunnerCandidate(2, "linux-admin-off", false)],
            disabled);
    }

    [Fact]
    public async Task Reader_FollowsTheOsAndAgentSelectors()
    {
        await SeedAsync();

        Assert.Equal([1], (await FindAsync(os: OsType.Windows)).Select(server => server.ServerId));
        Assert.Equal([2], (await FindAsync(agent: "builders")).Select(server => server.ServerId));
        Assert.Empty(await FindAsync(agent: "missing"));
    }

    [Fact]
    public void Reason_WithoutDisabledServers_IsUnchanged()
    {
        const string reason = "System stage 'system-prepare': no online pipeline runner is available.";

        Assert.Equal(reason, PipelineDisabledRunnerReason.Append(reason, []));
    }

    [Fact]
    public void Reason_NamesEachServerAndWhoDisabledIt_KeepingTheRecognisedPrefix()
    {
        var reason = PipelineDisabledRunnerReason.Append(
            "System stage 'system-prepare': no online pipeline runner is available.",
            [new DisabledRunnerCandidate(6, "WORKSTATION-01", true), new DisabledRunnerCandidate(2, "web-01", false)]);

        Assert.StartsWith("System stage 'system-prepare': no online pipeline runner is available. ", reason);
        Assert.Contains("WORKSTATION-01 (disabled automatically: its agent reported it cannot run pipelines;", reason);
        Assert.Contains("web-01 (disabled by an administrator: enable the pipeline runner on the server page)", reason);
    }

    [Fact]
    public void Reason_CapsTheNamedServers()
    {
        var many = Enumerable.Range(1, PipelineDisabledRunnerReason.MaxNamedServers + 2)
            .Select(id => new DisabledRunnerCandidate(id, $"srv-{id}", false))
            .ToArray();

        var reason = PipelineDisabledRunnerReason.Append("Stage 'Build': no online pipeline runner available.", many);

        Assert.Contains($"srv-{PipelineDisabledRunnerReason.MaxNamedServers}", reason);
        Assert.DoesNotContain($"srv-{PipelineDisabledRunnerReason.MaxNamedServers + 1}", reason);
        Assert.EndsWith("; and 2 more.", reason);
    }

    [Fact]
    public async Task ReadyStage_WithNoCandidate_ReportsTheDisabledRunners()
    {
        var targets = Substitute.For<IPipelineRunnerTargetReader>();
        targets.FindCandidateTargetServerIdsAsync(
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<OsType>(),
                Arg.Any<int?>(), Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new List<int>());
        targets.FindDisabledRunnerCandidatesAsync(
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), OsType.Windows,
                OrganizationId, Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns([new DisabledRunnerCandidate(6, "WORKSTATION-01", true)]);
        var selector = new PipelineReadyStageServerSelector(
            targets, new PipelineDispatchServerResolver(targets), NullLogger.Instance);

        var resolution = await selector.ResolveAsync(
            1, "Build", new PipelineStageDefinition { Name = "Build", Os = "windows" }, new Dictionary<string, string>(),
            OrganizationId, false, null, null, Ct);

        Assert.Null(resolution.Server);
        Assert.NotNull(resolution.Reason);
        Assert.Contains("no online pipeline runner available", resolution.Reason);
        Assert.Contains("WORKSTATION-01 (disabled automatically", resolution.Reason);
    }
}
