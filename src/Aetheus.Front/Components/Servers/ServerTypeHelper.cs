// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers;

public static class ServerTypeHelper
{
    public static string GetIcon(ServerType type) => type switch
    {
        ServerType.Normal => "dns",
        ServerType.Build => "build",
        ServerType.Docker => "inventory_2",
        _ => "dns"
    };

    public static LyraTone GetBadgeStyle(ServerType type) => type switch
    {
        ServerType.Normal => LyraTone.Accent,
        ServerType.Build => LyraTone.Warning,
        ServerType.Docker => LyraTone.Neutral,
        _ => LyraTone.Neutral
    };
}
