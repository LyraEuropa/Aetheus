// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Aetheus.Telemetry;

internal static class AetheusRequestPerformanceExtensions
{
    internal const string FormerConfigurationSection = "OmniPerformance";

    /// <summary>
    /// Decision of 2026-10-07: the requests are measured by the collector of LyraEuropa.Diagnostics, the
    /// package the host may also use for a page of its own; this package only exports what it measured, as
    /// the per-route gauges of <see cref="RequestPerformanceMetrics"/>. Safe to call more than once.
    ///
    /// The 24-hour window is a default, not a decision taken for the host: it is registered only when no
    /// one registered the collector before, and ahead of the collector's own configuration binding, so
    /// <c>LyraPerformance:Window</c> and every later <c>AddLyraPerformanceCollector</c> delegate still win.
    /// A host that registered the collector first keeps the window it chose.
    ///
    /// The section was named <c>OmniPerformance</c> before the package was renamed from OmniEurope.Diagnostics:
    /// a host that still sets it is read as before, and <c>LyraPerformance</c> wins when both are set.
    /// </summary>
    internal static IServiceCollection AddAetheusRequestPerformanceMetrics(this IServiceCollection services)
    {
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(RequestPerformanceRecorder)))
        {
            services.Configure<PerformanceOptions>(options => options.Window = RequestPerformanceMetrics.DefaultWindow);
            services.AddOptions<PerformanceOptions>().BindConfiguration(FormerConfigurationSection);
        }
        services.AddLyraPerformanceCollector();
        if (services.Any(descriptor => descriptor.ServiceType == typeof(RequestPerformanceMetrics)))
            return services;

        services.TryAddSingleton(provider => new RequestPerformanceMetrics(
            provider.GetRequiredService<RequestPerformanceRecorder>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<RequestPerformanceMetrics>());
        return services;
    }
}
