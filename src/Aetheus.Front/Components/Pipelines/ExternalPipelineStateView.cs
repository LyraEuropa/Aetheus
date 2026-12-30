// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>R-11: how the state of an external repository pipeline file reads (badge tone, icon, label key).</summary>
internal static class ExternalPipelineStateView
{
    public static LyraTone Tone(ExternalPipelineImportState state) => state switch
    {
        ExternalPipelineImportState.Imported => LyraTone.Info,
        ExternalPipelineImportState.ChangedSinceImport => LyraTone.Warning,
        ExternalPipelineImportState.Refused => LyraTone.Danger,
        _ => LyraTone.Neutral
    };

    public static LyraIconName Icon(ExternalPipelineImportState state) => state switch
    {
        ExternalPipelineImportState.Imported => LyraIconName.Lock,
        ExternalPipelineImportState.ChangedSinceImport => LyraIconName.Sync,
        ExternalPipelineImportState.Refused => LyraIconName.Close,
        ExternalPipelineImportState.NameTaken => LyraIconName.LockOpen,
        _ => LyraIconName.Download
    };

    public static string LabelKey(ExternalPipelineImportState state) => state switch
    {
        ExternalPipelineImportState.Imported => "ExternalPipelineStateImported",
        ExternalPipelineImportState.ChangedSinceImport => "ExternalPipelineStateChanged",
        ExternalPipelineImportState.Refused => "ExternalPipelineStateRefused",
        ExternalPipelineImportState.NameTaken => "ExternalPipelineStateNameTaken",
        _ => "ExternalPipelineStateAvailable"
    };

    public static bool CanImport(ExternalPipelineImportState state)
        => state is ExternalPipelineImportState.Available or ExternalPipelineImportState.ChangedSinceImport;
}
