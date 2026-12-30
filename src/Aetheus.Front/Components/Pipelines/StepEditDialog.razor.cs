// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

public partial class StepEditDialog
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;

    [Parameter] public PipelineStepDefinition? Step { get; set; }

    private string _name = string.Empty;
    private string _shell = string.Empty;
    private int _timeout = PipelineStepDefinition.DefaultTimeoutSeconds;

    protected override void OnParametersSet()
    {
        if (Step is not null)
        {
            _name = Step.Name;
            _shell = Step.Shell;
            _timeout = Step.EffectiveTimeoutSeconds();
        }
    }

    private void OnSave()
    {
        // FRONT-014: the dialog edits three fields of a wide record; every other one (Condition,
        // WorkingDirectory, Type and the type's own options) is kept, so renaming a conditional step
        // never makes it unconditional.
        var result = (Step ?? new PipelineStepDefinition()) with
        {
            Name = _name,
            Shell = _shell,
            TimeoutSeconds = WrittenTimeoutSeconds()
        };
        Dialog.Close(result);
    }

    // A step that did not write timeout_seconds keeps it unwritten while the field still shows the default: written,
    // a trigger step would start applying a 300 s timeout nobody chose.
    private int? WrittenTimeoutSeconds() =>
        Step?.TimeoutSeconds is null && _timeout == PipelineStepDefinition.DefaultTimeoutSeconds ? null : _timeout;

    private void OnCancel()
    {
        Dialog.Close(null);
    }
}
