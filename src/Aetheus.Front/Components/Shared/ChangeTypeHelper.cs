// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

public static class ChangeTypeHelper
{
    public static LyraTone GetBadgeStyle(ChangeType type) => type switch
    {
        ChangeType.Created => LyraTone.Success,
        ChangeType.Updated => LyraTone.Accent,
        ChangeType.Deleted => LyraTone.Danger,
        _ => LyraTone.Neutral
    };
}
