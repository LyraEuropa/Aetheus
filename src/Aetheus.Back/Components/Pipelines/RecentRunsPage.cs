// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>R-46: how many runs <c>GET api/pipelines/runs/recent</c> returns: twenty unless the caller asks
/// for another page size, never more than the pagination ceiling.</summary>
public static class RecentRunsPage
{
    public const int Default = 20;

    public const int Max = 200;
}
