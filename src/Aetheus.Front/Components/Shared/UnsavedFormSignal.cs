// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Components.Forms;

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// Placed in the form of a page, tells <see cref="UnsavedChangesGate"/> when a field was changed since the form opened
/// or was last submitted with valid values. A form in a dialog does not need it: nothing behind the dialog can be
/// reached while it is open. A page whose draft is not in a form says itself when it is dirty (<see cref="IsDirty"/>).
/// </summary>
public sealed class UnsavedFormSignal : ComponentBase, IDisposable
{
    [Inject] private UnsavedChangesGate Gate { get; set; } = default!;

    /// <summary>What says the draft is unsaved, instead of the fields of the form around it.</summary>
    [Parameter] public Func<bool>? IsDirty { get; set; }

    [CascadingParameter] private EditContext? Form { get; set; }

    private EditContext? _watched;
    private IDisposable? _registration;
    private bool _changed;
    private bool _submitted;

    protected override void OnInitialized() => _registration = Gate.Register(() => IsDirty?.Invoke() ?? IsFormDirty());

    protected override void OnParametersSet()
    {
        if (ReferenceEquals(_watched, Form)) return;
        // Another model behind the same form: what was typed in the former one is gone already.
        Unwatch();
        (_watched, _changed, _submitted) = (Form, false, false);
        if (_watched is null) return;
        _watched.OnFieldChanged += OnFieldChanged;
        _watched.OnValidationRequested += OnSubmitted;
    }

    private bool IsFormDirty() => _changed && !(_submitted && !_watched!.GetValidationMessages().Any());

    private void OnFieldChanged(object? sender, FieldChangedEventArgs args) => (_changed, _submitted) = (true, false);

    private void OnSubmitted(object? sender, ValidationRequestedEventArgs args) => _submitted = true;

    private void Unwatch()
    {
        if (_watched is null) return;
        _watched.OnFieldChanged -= OnFieldChanged;
        _watched.OnValidationRequested -= OnSubmitted;
    }

    public void Dispose()
    {
        Unwatch();
        _registration?.Dispose();
    }
}
