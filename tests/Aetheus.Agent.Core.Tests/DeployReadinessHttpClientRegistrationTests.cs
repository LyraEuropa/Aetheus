// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Extensions;
using Aetheus.Agent.Core.Operations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// O-39e: the readiness probe of <c>type: deploy</c> takes its client from <see cref="IHttpClientFactory"/> under
/// <see cref="DeployOperationExecutor.ReadinessHttpClientName"/>. The run tests substitute that factory; these tests
/// build the agent's real container (<c>AddAgentCore</c>, as the agent host does) and check what production gets.
/// </summary>
public sealed class DeployReadinessHttpClientRegistrationTests
{
    private static ServiceProvider AgentServices()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Aetheus:ServerUrl"] = "https://aetheus.example.com",
                ["Aetheus:WorkDirectory"] = Path.Combine(Path.GetTempPath(), "aetheus-readiness-di")
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAgentCore(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void TheReadinessClient_HasTheFiveSecondTimeout()
    {
        using var provider = AgentServices();

        using var client = provider.GetRequiredService<IHttpClientFactory>()
            .CreateClient(DeployOperationExecutor.ReadinessHttpClientName);

        Assert.Equal(TimeSpan.FromSeconds(5), client.Timeout);
    }

    [Fact]
    public void TheReadinessClient_FollowsNoRedirect_AndGoesThroughNoProxy()
    {
        using var provider = AgentServices();

        using var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(DeployOperationExecutor.ReadinessHttpClientName);

        var primary = PrimaryHandler(handler);
        var sockets = Assert.IsType<SocketsHttpHandler>(primary);
        Assert.False(sockets.AllowAutoRedirect);
        Assert.False(sockets.UseProxy);
        Assert.False(sockets.UseCookies);
    }

    [Fact]
    public void TheDeployExecutor_IsBuiltByTheContainer_WithTheFactory()
    {
        using var provider = AgentServices();

        // The executor's constructor takes IHttpClientFactory: the container that registers it must supply one.
        var executor = ActivatorUtilities.CreateInstance<DeployOperationExecutor>(provider);

        Assert.True(executor.CanHandle(Shared.Components.Tasks.OperationKind.PipelineDeploy));
        Assert.True(provider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IHttpClientFactory)));
        Assert.Contains(provider.GetServices<IOperationExecutor>(), registered => registered is DeployOperationExecutor);
    }

    private static HttpMessageHandler PrimaryHandler(HttpMessageHandler handler)
    {
        var current = handler;
        while (current is DelegatingHandler delegating)
            current = delegating.InnerHandler ?? throw new InvalidOperationException("A delegating handler has no inner handler.");
        return current;
    }
}
