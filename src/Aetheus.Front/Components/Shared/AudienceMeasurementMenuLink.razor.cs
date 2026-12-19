// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http.Json;
using System.Text.Json;

namespace Aetheus.Front.Components.Shared;

public partial class AudienceMeasurementMenuLink
{
    internal const string ConfigurationPath = "aetheus-analytics/v1/configuration";

    [Inject] private IHttpClientFactory HttpFactory { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    private bool _visible;

    /// <summary>True only when the static host states that the information page is enabled.</summary>
    internal static bool IsPageEnabled(JsonElement configuration) =>
        configuration.ValueKind == JsonValueKind.Object
        && configuration.TryGetProperty("privacyPage", out var flag)
        && flag.ValueKind == JsonValueKind.True;

    protected override async Task OnInitializedAsync()
    {
        try
        {
            using var http = HttpFactory.CreateClient();
            http.BaseAddress = new Uri(Nav.BaseUri);
            var configuration = await http.GetFromJsonAsync<JsonElement>(ConfigurationPath, JsonOptions.Web);
            _visible = IsPageEnabled(configuration);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException)
        {
            // The host (or the development server) does not serve the configuration: no link.
            _visible = false;
        }
    }
}
