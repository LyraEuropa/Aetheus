// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.BugReports;

public static class BugReportsModuleExtensions
{
    public static IServiceCollection AddBugReportsModule(this IServiceCollection services)
    {
        services.AddScoped<IBugReportKeyRepository, BugReportKeyRepository>();
        services.AddScoped<IBugReportKeyService, BugReportKeyService>();
        services.AddScoped<IBugReportRepository, BugReportRepository>();
        services.AddScoped<IBugReportService, BugReportService>();
        // Singletons: the limiter holds the per-key windows, the store holds no per-request state.
        services.AddSingleton<BugReportRateLimiter>();
        services.AddSingleton<IBugReportScreenshotStore, BugReportScreenshotStore>();
        return services;
    }
}
