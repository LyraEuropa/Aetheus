// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.PortAllocation;
using Aetheus.Back.Components.VariableLibraries;
using Aetheus.Back.Components.Vaults;
using Aetheus.Shared.Components.Git;
using Aetheus.Shared.Components.PortRegistry;
using Aetheus.Shared.Components.VariableLibraries;
using Aetheus.Shared.Components.Vaults;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>2026-11-22: a Compose service on the host network (a TURN server with <c>network_mode: host</c>) fights for its ports
/// with a second deployment on the same server. The wizard names it; when the mode is read from a variable, the QA library gets
/// <c>bridge</c> and the production value is the operator's.</summary>
public sealed class PipelineProductionSetupHostNetworkTests
{
    private const int ProjectId = 7;
    private const int LibraryId = 101;
    private const int QaLibraryId = 102;
    private const int VaultId = 201;
    private const int RepositoryId = 5;
    private static readonly string ComposePath = PipelineProductionSetupServiceTests.ComposePath;

    private const string InterpolatedCompose = """
        services:
          front:
            ports:
              - "127.0.0.1:${PORT_FRONT:?}:80"
          turn:
            image: coturn/coturn
            network_mode: ${TURN_NETWORK_MODE:-host}
        """;

    private readonly IGitLightService _git = Substitute.For<IGitLightService>();
    private readonly IVariableLibraryService _libraries = Substitute.For<IVariableLibraryService>();
    private readonly PipelineProductionSetupService _sut;
    private readonly List<(int LibraryId, List<CreateVariableEntryRequest> Entries)> _imports = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PipelineProductionSetupHostNetworkTests()
    {
        var pipelines = Substitute.For<IPipelineRepository>();
        var vaults = Substitute.For<IVaultService>();
        var ports = Substitute.For<IPortAllocationService>();
        var configuration = Substitute.For<IProjectConfigRepositoryService>();
        _sut = new PipelineProductionSetupService(
            pipelines, _git, _libraries, vaults, ports, configuration, Substitute.For<IAuditService>(),
            Substitute.For<IPipelineSetupServerRepository>(), NullLogger<PipelineProductionSetupService>.Instance);
        pipelines.GetProjectNameAsync(ProjectId, Arg.Any<CancellationToken>()).Returns("Atlas");
        _libraries.GetLibrariesAsync(Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<PaginationRequest?>(), Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new PaginatedResult<VariableLibraryDto>
            {
                Items =
                [
                    new VariableLibraryDto { Id = LibraryId, Name = "atlas.prod", ProjectId = ProjectId },
                    new VariableLibraryDto { Id = QaLibraryId, Name = "atlas.qa", ProjectId = ProjectId }
                ]
            });
        vaults.GetVaultsAsync(Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<PaginationRequest?>(), Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new PaginatedResult<VaultDto>
            {
                Items = [new VaultDto { Id = VaultId, Name = "atlas.prod", ProjectId = ProjectId }]
            });
        _libraries.ExportEntriesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        vaults.ExportSecretKeysAsync(VaultId, Arg.Any<CancellationToken>()).Returns([]);
        ports.GetTargetsAsync(LibraryId, Arg.Any<CancellationToken>()).Returns(new PortAllocationTargetsDto
        {
            Servers = [new PortAllocationTargetDto { ServerId = 4, ServerName = "vps" }],
            ProjectId = ProjectId
        });
        _libraries.ImportEntriesAsync(Arg.Any<int>(), Arg.Any<List<CreateVariableEntryRequest>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _imports.Add((call.ArgAt<int>(0), call.ArgAt<List<CreateVariableEntryRequest>>(1)));
                return 0;
            });
        vaults.ImportSecretsAsync(VaultId, Arg.Any<List<CreateVaultSecretRequest>>(), Arg.Any<CancellationToken>()).Returns(0);
        configuration.EnsureAsync(ProjectId, Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(new ProjectConfigRepositoryDto { Id = 9, Name = "Atlas configuration", Slug = "atlas-config", Created = true });
    }

    private void TheRepositoryHoldsTheComposeFile(string compose)
    {
        _git.GetRepositoriesAsync(ProjectId, Arg.Any<CancellationToken>())
            .Returns([new GitLightRepoDto { Id = RepositoryId, ProjectId = ProjectId, DefaultBranch = "main" }]);
        _git.GetTreeAsync(RepositoryId, "main", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call => TreeOf(call.ArgAt<string?>(2)));
        _git.GetBlobAsync(RepositoryId, "main", ComposePath, Arg.Any<CancellationToken>())
            .Returns(new GitLightBlobDto { Path = ComposePath, Content = compose });
    }

    private static List<GitLightTreeEntryDto> TreeOf(string? directory)
    {
        var prefix = string.IsNullOrEmpty(directory) ? string.Empty : directory + "/";
        if (!ComposePath.StartsWith(prefix, StringComparison.Ordinal)) return [];
        var rest = ComposePath[prefix.Length..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        var name = slash < 0 ? rest : rest[..slash];
        return
        [
            new GitLightTreeEntryDto
            {
                Name = name,
                Path = prefix + name,
                Type = slash < 0 ? GitTreeEntryType.Blob : GitTreeEntryType.Tree
            }
        ];
    }

    private static PipelineProductionApplyRequest Request(Dictionary<string, string>? values = null) => new()
    {
        ProjectId = ProjectId,
        ComposeFile = ComposePath,
        Server = "vps",
        Values = values ?? []
    };

    private List<CreateVariableEntryRequest> ImportedInto(int libraryId) =>
        [.. _imports.Where(item => item.LibraryId == libraryId).SelectMany(item => item.Entries)];

    [Fact]
    public async Task Analysis_NamesAHardCodedHostNetworkService_WithNoVariable()
    {
        TheRepositoryHoldsTheComposeFile("""
            services:
              turn:
                image: coturn/coturn
                network_mode: host
            """);

        var analysis = await _sut.AnalyzeAsync(ProjectId, ComposePath, Ct);

        var service = Assert.Single(analysis.HostNetworkServices);
        Assert.Equal("turn", service.Service);
        Assert.Null(service.Variable);
    }

    [Fact]
    public async Task Analysis_NamesTheVariable_OfAnInterpolatedHostNetworkService()
    {
        TheRepositoryHoldsTheComposeFile(InterpolatedCompose);

        var analysis = await _sut.AnalyzeAsync(ProjectId, ComposePath, Ct);

        var service = Assert.Single(analysis.HostNetworkServices);
        Assert.Equal("turn", service.Service);
        Assert.Equal("TURN_NETWORK_MODE", service.Variable);
    }

    [Fact]
    public async Task Apply_GivesTheQaLibraryBridge_AndLeavesProductionToTheOperator()
    {
        TheRepositoryHoldsTheComposeFile(InterpolatedCompose);

        var result = await _sut.ApplyAsync(Request(), Ct);

        var qa = Assert.Single(ImportedInto(QaLibraryId));
        Assert.Equal("TURN_NETWORK_MODE", qa.Key);
        Assert.Equal("bridge", qa.Value);
        Assert.Equal(ProductionEntryOutcome.Created, Assert.Single(result.QaEntries).Outcome);
        Assert.DoesNotContain(ImportedInto(LibraryId), entry => entry.Key == "TURN_NETWORK_MODE");
        Assert.DoesNotContain(result.Entries, entry => entry.Name == "TURN_NETWORK_MODE");
    }

    [Fact]
    public async Task Apply_WritesTheProductionValue_TheOperatorTyped()
    {
        TheRepositoryHoldsTheComposeFile(InterpolatedCompose);

        var result = await _sut.ApplyAsync(Request(new Dictionary<string, string> { ["TURN_NETWORK_MODE"] = "bridge" }), Ct);

        var prod = Assert.Single(ImportedInto(LibraryId), entry => entry.Key == "TURN_NETWORK_MODE");
        Assert.Equal("bridge", prod.Value);
        Assert.Contains(result.Entries, entry => entry.Name == "TURN_NETWORK_MODE" && entry.Outcome == ProductionEntryOutcome.Created);
    }

    [Fact]
    public async Task Apply_KeepsAQaEntry_TheLibraryAlreadyHolds()
    {
        TheRepositoryHoldsTheComposeFile(InterpolatedCompose);
        _libraries.ExportEntriesAsync(QaLibraryId, Arg.Any<CancellationToken>())
            .Returns([new VariableEntryDto { Id = 3, Key = "TURN_NETWORK_MODE", Value = "host" }]);

        var result = await _sut.ApplyAsync(Request(), Ct);

        Assert.Empty(ImportedInto(QaLibraryId));
        Assert.Equal(ProductionEntryOutcome.Kept, Assert.Single(result.QaEntries).Outcome);
    }
}
