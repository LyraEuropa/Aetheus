// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>R-46: how many runs <c>GET api/pipelines/runs/recent</c> returns: twenty unless the caller asks
/// for another page size, never more than the pagination ceiling. The runs not finished are all returned, first, even when
/// they alone exceed the page size (D23-1).</summary>
public static class RecentRunsPage
{
    public const int Default = 20;

    public const int Max = 200;
}
