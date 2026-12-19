// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Caching.Memory;

namespace Aetheus.Back.Components.Docker;

public static class DockerModuleExtensions
{
    public static IServiceCollection AddDockerModule(this IServiceCollection services)
    {
        services.AddScoped<IDockerRepository, DockerRepository>();
        services.AddScoped<IDockerContainerNoteRepository, DockerContainerNoteRepository>();
        services.AddScoped<IDockerContainerNoteService, DockerContainerNoteService>();
        // Stateless over the shared IMemoryCache: the heartbeat ingestion drops a server's cached inventory through it.
        services.AddSingleton<IDockerInventoryCache, DockerInventoryCache>();
        services.AddKeyedScoped<IDockerService, DockerService>("inner");
        services.AddScoped<IDockerService>(sp =>
            new CachedDockerService(
                sp.GetRequiredKeyedService<IDockerService>("inner"),
                sp.GetRequiredService<IMemoryCache>()));
        return services;
    }
}
