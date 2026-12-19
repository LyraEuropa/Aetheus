// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Collectors;
using Aetheus.Agent.Core.Extensions;
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Services;
using Aetheus.Agent.Linux;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// The agent's real composition (the host builder, <see cref="AgentCoreServiceCollectionExtensions.AddAgentCore"/> and
/// the Linux platform services Program.cs adds), built with every registration validated: a constructor parameter
/// that no registration satisfies (a new ILogger, a new collaborator) fails here instead of at the agent's start.
/// The Windows host adds its own platform services to the same AddAgentCore graph.
/// </summary>
public sealed class AgentHostCompositionTests : IDisposable
{
    private readonly string _contentRoot = Directory.CreateTempSubdirectory("aetheus-agent-host-").FullName;

    public void Dispose() => TestDirectories.Delete(_contentRoot);

    private IHost BuildLinuxAgentHost()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = _contentRoot,
            EnvironmentName = Environments.Production
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aetheus:ServerUrl"] = "https://aetheus.example.com",
            ["Aetheus:WorkDirectory"] = Path.Combine(_contentRoot, "work")
        });
        builder.Services.AddAgentCore(builder.Configuration);
        builder.Services.AddLinuxAgentPlatform();
        // Production hosts do not validate on build; the test does, for the whole graph and its scopes.
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        }));
        return builder.Build();
    }

    [Fact]
    public void TheLinuxAgentComposition_BuildsWithEveryRegistrationValidated()
    {
        using var host = BuildLinuxAgentHost();

        Assert.NotNull(host.Services);
    }

    [Fact]
    public void TheServicesThatNowTakeALogger_AreResolvedFromTheRealComposition()
    {
        using var host = BuildLinuxAgentHost();

        // O-39 gave these an ILogger constructor parameter; BufferedLogForwarder takes PollingService's logger, whose
        // constructor the validation above already checked.
        Assert.IsType<ServerApiClient>(host.Services.GetRequiredService<IServerApiClient>());
        Assert.IsType<SudoersHashCollector>(host.Services.GetRequiredService<ISudoersHashCollector>());
        Assert.NotNull(host.Services.GetRequiredService<ScannerSourceProjectionManager>());
    }
}
