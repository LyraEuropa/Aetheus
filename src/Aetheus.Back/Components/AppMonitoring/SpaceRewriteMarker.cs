// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.AppMonitoring;

/// <summary>
/// How the stored « Libérer la place » queue says a rewrite is running. The Projects module owns and writes that
/// queue; this module sizes the tables it rewrites and cannot reach up to it, so it reads the stored row itself.
/// </summary>
internal static class SpaceRewriteMarker
{
    /// <summary>The settings row holding the queue. Not one of the keys the settings API reads or writes.</summary>
    public const string SettingKey = "ReclaimSpace:Tasks";

    /// <summary>What the stored JSON holds for a running request. No text of a request can contain it: its quotes
    /// would be escaped.</summary>
    public const string RunningState = "\"state\":\"Running\"";
}
