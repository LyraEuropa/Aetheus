// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Tasks;
using Aetheus.Front.Components.Users;
using UsersPage = Aetheus.Front.Components.Users.Users;

namespace Aetheus.Front.Tests.Pages;

/// <summary>
/// Tests for static helper methods across various page components.
/// </summary>
public class StaticMethodBatchTests
{
    // --- TaskListView.GetTaskBadge ---

    [Theory]
    [InlineData(TaskExecutionStatus.Success, LyraTone.Success)]
    [InlineData(TaskExecutionStatus.Failed, LyraTone.Danger)]
    [InlineData(TaskExecutionStatus.Timeout, LyraTone.Danger)]
    [InlineData(TaskExecutionStatus.Running, LyraTone.Accent)]
    [InlineData(TaskExecutionStatus.Cancelled, LyraTone.Warning)]
    [InlineData(TaskExecutionStatus.Pending, LyraTone.Neutral)]
    [InlineData(TaskExecutionStatus.Assigned, LyraTone.Neutral)]
    public void Tasks_GetTaskBadge(TaskExecutionStatus status, LyraTone expected)
    {
        Assert.Equal(expected, TaskListView.GetTaskBadge(status));
    }

    // --- Users.GetRoleBadgeStyle ---

    [Theory]
    [InlineData("Admin", LyraTone.Danger)]
    [InlineData("admin", LyraTone.Danger)]
    [InlineData("Contributor", LyraTone.Accent)]
    [InlineData("contributor", LyraTone.Accent)]
    [InlineData("Reader", LyraTone.Accent)]
    [InlineData("reader", LyraTone.Accent)]
    [InlineData("CustomRole", LyraTone.Neutral)]
    [InlineData("", LyraTone.Neutral)]
    public void Users_GetRoleBadgeStyle(string role, LyraTone expected)
    {
        var method = typeof(UsersPage).GetMethod("GetRoleBadgeStyle",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var result = (LyraTone)method.Invoke(null, [role])!;
        Assert.Equal(expected, result);
    }
}
