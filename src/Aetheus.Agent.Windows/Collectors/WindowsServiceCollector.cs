// SPDX-License-Identifier: EUPL-1.2
using System.Runtime.Versioning;
using System.ServiceProcess;
using Aetheus.Agent.Core.Collectors;

namespace Aetheus.Agent.Windows.Collectors;

[SupportedOSPlatform("windows")]
public sealed class WindowsServiceCollector(ILogger<WindowsServiceCollector> logger) : IServiceCollector
{
    // A failed enumeration or an unreadable service throws: the heartbeat's cached collector then keeps the last
    // complete list instead of sending a partial or empty one the server would store as the host's services (W-1).
    public Task<List<ServiceInfoDto>> CollectAsync(CancellationToken ct = default)
    {
        var controllers = ServiceController.GetServices();
        try
        {
            var services = WindowsServiceInventory.Build(
                controllers.Select(static sc => new ServiceControllerEntry(sc)),
                (name, ex) => logger.LogDebug(ex, "Start type of Windows service {Service} is unreadable", name));
            return Task.FromResult(services);
        }
        finally
        {
            foreach (var sc in controllers)
                sc.Dispose();
        }
    }

    private sealed class ServiceControllerEntry(ServiceController sc) : IWindowsServiceEntry
    {
        public string Name => sc.ServiceName;
        public string Status => sc.Status.ToString();
        public bool IsRunning => sc.Status == ServiceControllerStatus.Running;
        public bool IsDisabled => sc.StartType == ServiceStartMode.Disabled;
    }
}
