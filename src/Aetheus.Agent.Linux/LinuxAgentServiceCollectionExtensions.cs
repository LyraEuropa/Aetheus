// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Collectors;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Services;
using Aetheus.Agent.Linux.Collectors;
using Aetheus.Agent.Linux.Executors;
using Aetheus.Agent.Linux.Services;

namespace Aetheus.Agent.Linux;

/// <summary>
/// The Linux implementations the shared agent core needs. One place for Program.cs and for the test that builds the
/// agent's real service provider, so a service the core resolves and no host registers fails a test, not a start.
/// </summary>
internal static class LinuxAgentServiceCollectionExtensions
{
    internal static IServiceCollection AddLinuxAgentPlatform(this IServiceCollection services)
    {
        services.AddSingleton<ICredentialProtector, LinuxCredentialProtector>();
        services.AddSingleton<LinuxMetricsCollector>();
        services.AddSingleton<IMetricsCollector>(sp => sp.GetRequiredService<LinuxMetricsCollector>());
        services.AddSingleton<IHostMemoryReader>(sp => sp.GetRequiredService<LinuxMetricsCollector>());
        services.AddSingleton<IServiceCollector, LinuxServiceCollector>();
        services.AddSingleton<IExecutor, LinuxShellExecutor>();
        return services;
    }
}
