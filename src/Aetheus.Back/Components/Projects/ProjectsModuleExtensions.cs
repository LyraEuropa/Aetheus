// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

public static class ProjectsModuleExtensions
{
    public static IServiceCollection AddProjectsModule(this IServiceCollection services)
    {
        services.AddScoped<IProjectRepository, ProjectRepository>();
        services.AddScoped<IProjectService, ProjectService>();
        services.AddScoped<IOrganizationOwnerRepository, OrganizationOwnerRepository>();
        services.AddScoped<IOrganizationOwnerService, OrganizationOwnerService>();
        services.AddScoped<IProjectStatusRepository, ProjectStatusRepository>();
        services.AddScoped<IProjectStatusService, ProjectStatusService>();
        services.AddScoped<IProjectDeletionRepository, ProjectDeletionRepository>();
        services.AddScoped<IProjectDeletionService, ProjectDeletionService>();
        services.AddScoped<IProjectDeletionStarter, ProjectDeletionStarter>();
        services.AddSingleton<ProjectDeletionTracker>();
        services.AddHostedService<ProjectDeletionRecoveryWorker>();
        services.AddHostedService<ProjectDeletionShutdownWaiter>();
        services.AddScoped<IProjectServerCleanupRepository, ProjectServerCleanupRepository>();
        services.AddScoped<IProjectServerCleanupGuardSource, ProjectServerCleanupGuardSource>();
        services.AddScoped<IProjectServerCleanupService, ProjectServerCleanupService>();
        services.AddScoped<IProjectDataRetentionRepository, ProjectDataRetentionRepository>();
        services.AddScoped<IProjectDataRetentionService, ProjectDataRetentionService>();
        services.AddScoped<IProjectNuGetPackageRepository, ProjectNuGetPackageRepository>();
        services.AddScoped<IProjectNuGetPackageService, ProjectNuGetPackageService>();
        services.AddHostedService<ProjectNuGetPackageWorker>();
        services.AddScoped<IProjectStorageRepository, ProjectStorageRepository>();
        services.AddScoped<IProjectStorageBudgetService, ProjectStorageBudgetService>();
        services.AddHostedService<ProjectStorageBudgetWorker>();
        services.AddScoped<IReclaimSpaceRepository, ReclaimSpaceRepository>();
        services.AddScoped<IReclaimSpaceService, ReclaimSpaceService>();
        services.AddScoped<IReclaimSpaceRunner, ReclaimSpaceRunner>();
        services.AddScoped<ReclaimSpaceQueue>();
        services.AddSingleton<ReclaimSpaceSignal>();
        services.AddSingleton<PurgedTablesTurn>();
        services.AddSingleton<ProjectStorageStateCache>();
        services.AddScoped<IPurgedTablesGate, PurgedTablesGate>();
        services.AddHostedService<ReclaimSpaceQueueWorker>();
        return services;
    }
}
