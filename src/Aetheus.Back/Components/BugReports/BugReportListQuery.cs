// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.BugReports;

/// <summary>The column header filters and sorts of the bug inbox. Each key is the grid column's key; a column absent
/// from this map is neither filterable nor sortable in the grid.</summary>
internal static class BugReportListQuery
{
    internal static readonly GridQueryMap<BugReport> Columns = new GridQueryMap<BugReport>()
        .Date("receivedAt", report => report.CreatedAt)
        .Text("appName", report => report.AppName)
        .Text("appVersion", report => report.AppVersion)
        .Text("userName", report => report.UserName)
        .Text("pageUrl", report => report.PageUrl)
        .Text("description", report => report.Description)
        .Enum("status", report => report.Status);
}
