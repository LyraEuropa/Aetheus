// SPDX-License-Identifier: EUPL-1.2

using LyraEuropa.Blazor.Components;
using Microsoft.AspNetCore.Components.Web;

namespace Aetheus.Front.Components.Projects;

/// <summary>
/// Onboarding checklist, one entry of a timeline per step. Purely presentational: it renders the states its caller
/// computed and never derives one itself. A step that carries a link is clickable as a whole
/// (mouse and keyboard), not only through its action link.
/// </summary>
public partial class OnboardingStepList
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;

    [Parameter, EditorRequired] public string Title { get; set; } = string.Empty;
    [Parameter, EditorRequired] public string Description { get; set; } = string.Empty;
    [Parameter, EditorRequired] public IReadOnlyList<OnboardingStep> Steps { get; set; } = [];

    /// <summary>When set, the heading shows a Done button that raises it (the caller then hides the list).</summary>
    [Parameter] public EventCallback OnDone { get; set; }

    /// <summary>The text of that button; "Done" when null.</summary>
    [Parameter] public string? DoneLabel { get; set; }

    /// <summary>The test id of that button; "onboarding-done" when null.</summary>
    [Parameter] public string? DoneTestId { get; set; }

    private static string StepCss(OnboardingStep step) => step.State switch
    {
        OnboardingStepState.Done => "onboarding-step is-done",
        OnboardingStepState.Blocked => "onboarding-step is-blocked",
        _ => "onboarding-step"
    };

    private static LyraTone StateBadgeVariant(OnboardingStepState state) => state switch
    {
        OnboardingStepState.Done => LyraTone.Success,
        OnboardingStepState.Blocked => LyraTone.Warning,
        _ => LyraTone.Accent
    };

    /// <summary>A step still to do waits (hourglass): the check mark is kept for what is done.</summary>
    private static RenderFragment StateIcon(OnboardingStepState state) => state is OnboardingStepState.Done or OnboardingStepState.Blocked
        ? BadgeIcon.ForState(StateBadgeVariant(state))
        : BadgeIcon.Of(LyraIconName.Hourglass);

    private string StateText(OnboardingStepState state) => state switch
    {
        OnboardingStepState.Done => L["Done"],
        OnboardingStepState.Blocked => L["OnboardingStepBlocked"],
        _ => L["OnboardingStepTodo"]
    };

    private static bool HasLink(OnboardingStep step) =>
        step.State != OnboardingStepState.Blocked && !string.IsNullOrWhiteSpace(step.Href);

    private void Open(OnboardingStep step)
    {
        if (HasLink(step))
            Nav.NavigateTo(step.Href!);
    }

    private void OnStepKeyDown(KeyboardEventArgs args, OnboardingStep step)
    {
        if (args.Key is "Enter" or " ")
            Open(step);
    }
}
