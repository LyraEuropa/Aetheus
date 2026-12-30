// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Configuration;

/// <summary>Operational timings shared by backend infrastructure services.</summary>
public static class BackendRuntimeDefaults
{
    public static readonly TimeSpan InfrastructureCacheDuration = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ReferenceDataCacheDuration = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan SchedulerCheckInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan TaskRecoveryCheckInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan GitProcessTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan GitWriteTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaintenanceInterval = TimeSpan.FromHours(1);
    public static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);
    public const int AuthenticatedUserRateLimit = 600;
    public const int AuthenticatedAgentRateLimit = 3000;
    public static readonly TimeSpan JwtClockSkew = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CorsPreflightMaxAge = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan OutboundRequestTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan RegistryRequestTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan GitLongRunningTimeout = TimeSpan.FromMinutes(10);
    /// <summary>How long the body of a push may take to arrive: 1000 MiB in two hours is about 1.2 Mbit/s.</summary>
    public static readonly TimeSpan GitPushTransferTimeout = TimeSpan.FromHours(2);
    /// <summary>How long the rest of a refused push is still received and thrown away, so that git reads the reason.</summary>
    public static readonly TimeSpan GitRefusedPushDiscardTimeout = TimeSpan.FromMinutes(30);
}
