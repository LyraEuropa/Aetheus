// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Servers;

public static class ServersModuleExtensions
{
    public static IServiceCollection AddServersModule(this IServiceCollection services)
    {
        services.AddScoped<IServerRepository, ServerRepository>();
        // Recette R-8: the daily reboots Aetheus schedules and the agents execute.
        services.AddScoped<IServerRebootRepository, ServerRebootRepository>();
        services.AddScoped<IServerRebootScheduleService, ServerRebootScheduleService>();
        services.AddScoped<IServerSystemUpdateRequestService, ServerSystemUpdateRequestService>();
        services.AddScoped<ServerRebootWorkCutter>();
        services.AddScoped<ServerRebootScheduler>();
        // O-36: the system updates a little before each scheduled reboot (Linux agents with the update grant).
        services.AddOptions<ServerSystemUpdateOptions>().BindConfiguration(ServerSystemUpdateOptions.SectionName);
        services.AddScoped<ServerSystemUpdateScheduler>();
        services.AddScoped<IServerRebootPlanSource, ServerRebootPlanSource>();
        // O-31 (option B): the reboot windows a launch must not overlap.
        services.AddScoped<IServerRebootWindowReader, ServerRebootWindowReader>();
        services.AddScoped<IServerRebootProgressReader, ServerRebootProgressReader>();
        services.AddHostedService<ServerRebootSchedulerService>();
        // Same scope as IServerRepository on purpose: both resolve the SAME AppDbContext, which is
        // what keeps one heartbeat one transaction after the split.
        services.AddScoped<IServerHeartbeatRepository, ServerHeartbeatRepository>();
        services.AddScoped<IServerRetirementRepository, ServerRetirementRepository>();
        services.AddScoped<IServerRetirementService, ServerRetirementService>();
        // ORG25-3: a server moves from one organization to another.
        services.AddScoped<IServerMoveRepository, ServerMoveRepository>();
        services.AddScoped<IServerMoveService, ServerMoveService>();
        services.AddScoped<ServerService>();
        // Segregated facets resolve to the same instance - consumers depend on the narrowest surface.
        services.AddScoped<IServerLifecycleService>(sp => sp.GetRequiredService<ServerService>());
        services.AddScoped<IServerHeartbeatService>(sp => sp.GetRequiredService<ServerService>());
        services.AddScoped<IServerServiceManagementService>(sp => sp.GetRequiredService<ServerService>());
        services.AddScoped<IServerAgentContactService>(sp => sp.GetRequiredService<ServerService>());
        services.AddScoped<IServerDiagnosticService>(sp => sp.GetRequiredService<ServerService>());
        // PLAN-010 lot 1: external TCP probe run by the timeout sweep when an agent goes silent.
        services.AddOptions<ServerReachabilityProbeOptions>().BindConfiguration(ServerReachabilityProbeOptions.SectionName);
        services.AddSingleton<ITcpReachabilityProber, TcpReachabilityProber>();
        services.AddScoped<IServerReachabilityRepository, ServerReachabilityRepository>();
        services.AddScoped<ServerReachabilityProbe>();
        services.AddHostedService<ServerTimeoutService>();
        services.AddHostedService<MetricsCleanupService>();
        // Audit observer and admin toast of this module's ServerWentOffline event (moved from the Shared
        // module, 2026-09-25).
        services.AddScoped<IDomainEventHandler<Events.ServerWentOfflineEvent>, DomainEventAuditHandler<Events.ServerWentOfflineEvent>>();
        services.AddScoped<IDomainEventHandler<Events.ServerWentOfflineEvent>, ServerOfflineNotificationHandler>();
        // Persist sudoers drift in the audit trail and administrator notifications so it remains
        // visible beyond connected browser sessions.
        services.AddScoped<IDomainEventHandler<Events.SudoersDriftDetectedEvent>, DomainEventAuditHandler<Events.SudoersDriftDetectedEvent>>();
        services.AddScoped<IDomainEventHandler<Events.SudoersDriftDetectedEvent>, SudoersDriftNotificationHandler>();
        // PLAN-010 lot 1: an OOM kill is kept in the audit trail and the administrators' notifications.
        services.AddScoped<IDomainEventHandler<Events.OomKillDetectedEvent>, DomainEventAuditHandler<Events.OomKillDetectedEvent>>();
        services.AddScoped<IDomainEventHandler<Events.OomKillDetectedEvent>, OomKillNotificationHandler>();
        // O-36: dpkg left half-done on a host, so its scheduled reboot was not done: audit trail, alert and notification.
        services.AddScoped<IDomainEventHandler<Events.HostPackagesInterruptedEvent>, DomainEventAuditHandler<Events.HostPackagesInterruptedEvent>>();
        services.AddScoped<IDomainEventHandler<Events.HostPackagesInterruptedEvent>, HostPackagesInterruptedNotificationHandler>();
        // A scheduled reboot given up at the end of its postponement (user decision 2026-12-21): the same trail.
        services.AddScoped<IDomainEventHandler<Events.ScheduledRebootSkippedEvent>, DomainEventAuditHandler<Events.ScheduledRebootSkippedEvent>>();
        services.AddScoped<IDomainEventHandler<Events.ScheduledRebootSkippedEvent>, ScheduledRebootSkippedNotificationHandler>();
        // Same durable trail for containers with host-escape settings (PLAN-010 lot 1).
        services.AddScoped<IDomainEventHandler<Events.DockerContainerRiskDetectedEvent>, DomainEventAuditHandler<Events.DockerContainerRiskDetectedEvent>>();
        services.AddScoped<IDomainEventHandler<Events.DockerContainerRiskDetectedEvent>, DockerContainerRiskNotificationHandler>();
        // And for a container that needs more memory than its limit, or a first limit (user decision 2026-12-01).
        services.AddScoped<IDomainEventHandler<Events.DockerContainerMemoryAlertEvent>, DomainEventAuditHandler<Events.DockerContainerMemoryAlertEvent>>();
        services.AddScoped<IDomainEventHandler<Events.DockerContainerMemoryAlertEvent>, DockerContainerMemoryNotificationHandler>();
        // And for a production container that stays stopped or restarting (recette R-77).
        services.AddScoped<IDomainEventHandler<Events.DockerContainerStoppedEvent>, DomainEventAuditHandler<Events.DockerContainerStoppedEvent>>();
        services.AddScoped<IDomainEventHandler<Events.DockerContainerStoppedEvent>, DockerContainerStoppedNotificationHandler>();
        services.AddScoped<IDomainEventHandler<Events.SshConfigChangedEvent>, DomainEventAuditHandler<Events.SshConfigChangedEvent>>();
        services.AddScoped<IDomainEventHandler<Events.SshConfigChangedEvent>, SshConfigChangeNotificationHandler>();
        return services;
    }
}
