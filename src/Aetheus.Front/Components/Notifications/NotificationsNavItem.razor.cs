// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Blazor.Components;

namespace Aetheus.Front.Components.Notifications;

public partial class NotificationsNavItem : IDisposable
{
    [Inject] private UserNotificationsFeed Feed { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    private static readonly RenderFragment BellIcon = builder =>
    {
        builder.OpenComponent<LyraIcon>(0);
        builder.AddComponentParameter(1, nameof(LyraIcon.Name), LyraIconName.Bell);
        builder.CloseComponent();
    };

    protected override async Task OnInitializedAsync()
    {
        Feed.OnChanged += OnFeedChanged;
        await Feed.EnsureStartedAsync();
    }

    private void OnFeedChanged() => _ = InvokeAsync(StateHasChanged);

    public void Dispose() => Feed.OnChanged -= OnFeedChanged;
}
