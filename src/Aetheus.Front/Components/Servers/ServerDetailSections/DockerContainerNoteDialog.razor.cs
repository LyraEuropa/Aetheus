// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

/// <summary>Recette R-80: edits the comment of one container; an emptied comment deletes it.</summary>
public partial class DockerContainerNoteDialog
{
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public string ContainerName { get; set; } = string.Empty;
    [Parameter] public string Comment { get; set; } = string.Empty;

    private DockerContainerNoteDialogModel _model = new();

    protected override void OnParametersSet() => _model = new DockerContainerNoteDialogModel { Comment = Comment };

    private void Submit(DockerContainerNoteDialogModel model) => Dialog.Close(new DockerContainerNoteDialogResult(model.Comment ?? string.Empty));
}

public sealed class DockerContainerNoteDialogModel
{
    [StringLength(DockerContainerNoteLimits.CommentMaxLength)]
    public string? Comment { get; set; }
}

public sealed record DockerContainerNoteDialogResult(string Comment);
