// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// The unsaved work on screen, asked about before a change of organization starts the pages again and drops it
/// (ORG25-2). A form registers itself (<see cref="UnsavedFormSignal"/>), a page with a draft of its own registers what
/// says it is dirty; <see cref="ActiveOrganizationService.SetActiveAsync"/> asks <see cref="MayDiscardAsync"/>, so every
/// way of changing organization is covered at once.
/// </summary>
public sealed class UnsavedChangesGate(LyraDialogService dialog, IStringLocalizer<AppStrings> localizer)
{
    private readonly List<Func<bool>> _sources = [];

    public bool HasUnsavedChanges => _sources.Exists(isDirty => isDirty());

    /// <summary>Declares work that may be unsaved, until the answer is disposed.</summary>
    public IDisposable Register(Func<bool> isDirty)
    {
        _sources.Add(isDirty);
        return new Registration(_sources, isDirty);
    }

    /// <summary>True when nothing is unsaved, or the user chose to drop it.</summary>
    public async Task<bool> MayDiscardAsync() =>
        !HasUnsavedChanges
        || await dialog.Confirm(localizer["UnsavedChangesDiscardConfirm"].Value, localizer["UnsavedChangesDiscard"].Value,
            new LyraConfirmOptions
            {
                Destructive = true,
                OkButtonText = localizer["UnsavedChangesDiscard"].Value,
                CancelButtonText = localizer["GoBack"].Value
            }).ConfigureAwait(false) == true;

    private sealed class Registration(List<Func<bool>> sources, Func<bool> isDirty) : IDisposable
    {
        public void Dispose() => sources.Remove(isDirty);
    }
}
