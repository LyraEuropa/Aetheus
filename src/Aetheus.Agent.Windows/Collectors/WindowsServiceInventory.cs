// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel;

namespace Aetheus.Agent.Windows.Collectors;

/// <summary>One service as enumerated from the Service Control Manager; each property may throw when the
/// service was deleted after the enumeration or when the agent account may not read it.</summary>
internal interface IWindowsServiceEntry
{
    string Name { get; }

    /// <summary>The status name reported to the server, for example "Running".</summary>
    string Status { get; }

    bool IsRunning { get; }

    /// <summary>The start type is Disabled.</summary>
    bool IsDisabled { get; }
}

/// <summary>Platform-independent decision of what the Windows agent reports as the host's service list (W-1). The
/// server replaces its stored list with whatever the heartbeat carries, so an incomplete list must never be reported:
/// a service whose status cannot be read fails the whole collection, and the heartbeat keeps the last complete
/// list. Only an unreadable start type is tolerated: the service is still listed, as not manageable.</summary>
internal static class WindowsServiceInventory
{
    public static List<ServiceInfoDto> Build(
        IEnumerable<IWindowsServiceEntry> entries,
        Action<string, Exception> onStartTypeUnreadable)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(onStartTypeUnreadable);

        var services = new List<ServiceInfoDto>();
        foreach (var entry in entries)
        {
            string status;
            bool isRunning;
            try
            {
                status = entry.Status;
                isRunning = entry.IsRunning;
            }
            catch (Exception ex) when (IsUnreadableService(ex))
            {
                throw new InvalidOperationException(
                    $"Windows service '{entry.Name}' could not be read; the service list is incomplete and is not reported.",
                    ex);
            }

            bool isManageable;
            try
            {
                isManageable = !entry.IsDisabled;
            }
            catch (Exception ex) when (IsUnreadableService(ex))
            {
                // The service exists (its status was read): it stays listed, but nothing is known about whether it
                // may be started, so it is not offered for management.
                onStartTypeUnreadable(entry.Name, ex);
                isManageable = false;
            }

            services.Add(new ServiceInfoDto
            {
                Name = entry.Name,
                Type = ServiceType.WindowsService,
                Status = status,
                IsRunning = isRunning,
                IsManageable = isManageable
            });
        }
        return services;
    }

    // ServiceController wraps an access-denied or missing-service Win32 error in InvalidOperationException.
    private static bool IsUnreadableService(Exception ex) => ex is InvalidOperationException or Win32Exception;
}
