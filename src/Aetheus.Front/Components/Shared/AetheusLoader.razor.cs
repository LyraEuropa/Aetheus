// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary> The product's loading indicator: LE's <see cref="LyraLogoLoader"/> with the Aetheus
/// plane. <see cref="Size"/> is LE's (1.5rem, 3rem, 5rem); <see cref="Centered"/> gives the loader
/// the width of its container, the mark in the middle, for a wait that stands in for a whole block.
/// </summary>
public partial class AetheusLoader
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter] public LyraControlSize Size { get; set; } = LyraControlSize.Medium;
    [Parameter] public bool Centered { get; set; } = true;
    [Parameter] public string? Class { get; set; }

    private string CssClass => string.Join(' ', new[]
    {
        "aetheus-loader",
        Centered ? "aetheus-loader-centered" : null,
        Class
    }.Where(value => !string.IsNullOrWhiteSpace(value)));
}
