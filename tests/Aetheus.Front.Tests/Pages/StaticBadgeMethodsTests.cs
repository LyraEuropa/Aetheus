// SPDX-License-Identifier: EUPL-1.2
using System.Reflection;
using Aetheus.Front.Components.Alerts;
using Aetheus.Front.Components.Audit;
using Aetheus.Front.Components.Plugins;
using Aetheus.Front.Components.Servers.ServerDetailSections;
using PipelinesComp = Aetheus.Front.Components.Shared.PipelineHelper;

namespace Aetheus.Front.Tests.Pages;

/// <summary>
/// Tests for private/internal static badge/style methods across page components.
/// These are tested via reflection for private methods.
/// </summary>
public class StaticBadgeMethodsTests
{
    private static object? InvokePrivateStatic(Type type, string methodName, params object?[] args)
    {
        var method = type.GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        return method.Invoke(null, args);
    }

    // --- Alerts.GetMetricBadgeStyle ---

    [Theory]
    [InlineData(MetricType.Cpu, LyraTone.Warning)]
    [InlineData(MetricType.Memory, LyraTone.Accent)]
    [InlineData(MetricType.Disk, LyraTone.Danger)]
    public void Alerts_GetMetricBadgeStyle(MetricType metric, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(Alerts), "GetMetricBadgeStyle", metric);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(AlertSeverity.Critical, LyraTone.Danger)]
    [InlineData(AlertSeverity.Warning, LyraTone.Warning)]
    [InlineData(AlertSeverity.Info, LyraTone.Accent)]
    public void Alerts_GetSeverityBadgeStyle(AlertSeverity severity, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(Alerts), "GetSeverityBadgeStyle", severity);
        Assert.Equal(expected, result);
    }

    // AuditActionPresentation.Badge is shared by audit lists, dialogs and entity trails.

    [Theory]
    [InlineData("Created", LyraTone.Success)]
    [InlineData("Updated", LyraTone.Accent)]
    [InlineData("Deleted", LyraTone.Danger)]
    [InlineData("Unknown", LyraTone.Neutral)]
    public void AuditAction_Badge(string action, LyraTone expected)
    {
        Assert.Equal(expected, AuditActionPresentation.Badge(action));
    }

    // --- PipelinesComp.GetTriggerIcon ---
    // Source: Webhook => "webhook", Schedule => "schedule", _ => "touch_app"

    [Theory]
    [InlineData(PipelineTriggerType.Manual, "touch_app")]
    [InlineData(PipelineTriggerType.Schedule, "schedule")]
    [InlineData(PipelineTriggerType.Webhook, "webhook")]
    public void Pipelines_GetTriggerIcon(PipelineTriggerType type, string expected)
    {
        var result = PipelinesComp.GetTriggerIcon(type);
        Assert.Equal(expected, result);
    }

    // --- PluginManagement.GetStatusBadgeStyle ---
    // Source: Enabled => Success, Disabled => Warning, Error => Danger, _ => Info

    [Theory]
    [InlineData(PluginStatus.Enabled, LyraTone.Success)]
    [InlineData(PluginStatus.Disabled, LyraTone.Warning)]
    [InlineData(PluginStatus.Error, LyraTone.Danger)]
    public void PluginManagement_GetStatusBadgeStyle(PluginStatus status, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(Aetheus.Front.Components.Plugins.PluginManagement), "GetStatusBadgeStyle", status);
        Assert.Equal(expected, result);
    }

    // --- ServerDockerSection.GetContainerBadge ---

    [Theory]
    [InlineData("running", LyraTone.Success)]
    [InlineData("exited", LyraTone.Danger)]
    [InlineData("paused", LyraTone.Warning)]
    [InlineData("restarting", LyraTone.Accent)]
    [InlineData("created", LyraTone.Neutral)]
    public void ServerDockerSection_GetContainerBadge(string state, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(DockerContainersTab), "GetContainerBadge", state);
        Assert.Equal(expected, result);
    }

    // --- DockerContainersTab.GetProjectAccentClass ---
    // Source: null => docker-project-accent-none, non-null => $"docker-project-accent-{hash % 8}"

    [Fact]
    public void ServerDockerSection_GetProjectAccentClass_Null()
    {
        var result = DockerContainersTab.GetProjectAccentClass(null);
        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void ServerDockerSection_GetProjectAccentClass_NonNull()
    {
        var result = DockerContainersTab.GetProjectAccentClass("my-project");
        Assert.StartsWith("docker-project-accent-", result);
    }

    // --- ServerRkhunterSection.GetScanBadgeStyle ---
    // Source: "clean" => Success, "warning" => Warning, _ => Secondary

    [Theory]
    [InlineData("clean", LyraTone.Success)]
    [InlineData("warning", LyraTone.Warning)]
    [InlineData("error", LyraTone.Neutral)]
    public void ServerRkhunterSection_GetScanBadgeStyle(string status, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(ServerRkhunterSection), "GetScanBadgeStyle", status);
        Assert.Equal(expected, result);
    }

    // --- ServerModulesSection.GetModuleStatusBadge ---

    [Theory]
    [InlineData(ServerModuleStatus.Active, LyraTone.Success)]
    [InlineData(ServerModuleStatus.Inactive, LyraTone.Neutral)]
    [InlineData(ServerModuleStatus.Error, LyraTone.Danger)]
    public void ServerModulesSection_GetModuleStatusBadge(ServerModuleStatus status, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(ServerModulesSection), "GetModuleStatusBadge", status);
        Assert.Equal(expected, result);
    }

    // --- ManageableServiceGrid.FormatType ---
    // Source: Systemd => "Systemd", Docker => "Docker", WindowsService => "Windows", _ => type.ToString()

    [Theory]
    [InlineData(ServiceType.Systemd, "Systemd")]
    [InlineData(ServiceType.Docker, "Docker")]
    [InlineData(ServiceType.WindowsService, "Windows")]
    public void ServerServicesSection_FormatType(ServiceType type, string expected)
    {
        var result = ManageableServiceGrid.FormatType(type);
        Assert.Equal(expected, result);
    }

    // --- ServerServicesSection.HasDedicatedModule ---

    [Theory]
    [InlineData("apache2", true)]
    [InlineData("postfix", true)]
    [InlineData("dovecot", true)]
    [InlineData("nginx", false)]
    [InlineData("sshd", false)]
    public void ServerServicesSection_HasDedicatedModule(string serviceName, bool expected)
    {
        Assert.Equal(expected, ServerServicesSection.HasDedicatedModule(serviceName));
    }

    // --- ServerConfigSection.GetChangeBadgeStyle ---
    // Source: "pull"|"create"|"deploy"|"enable" => Success, "update" => Info, "unchanged" => Light, _ => Secondary

    [Theory]
    [InlineData("create", LyraTone.Success)]
    [InlineData("pull", LyraTone.Success)]
    [InlineData("deploy", LyraTone.Success)]
    [InlineData("enable", LyraTone.Success)]
    [InlineData("update", LyraTone.Accent)]
    [InlineData("unchanged", LyraTone.Neutral)]
    [InlineData("other", LyraTone.Neutral)]
    public void ServerConfigSection_GetChangeBadgeStyle(string action, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(ServerConfigSection), "GetChangeBadgeStyle", action);
        Assert.Equal(expected, result);
    }

    // --- ServerAppsSection.GetAppStatusBadge ---
    // Source: Running => Success, Stopped => Light, Error => Danger, _ => Warning

    [Theory]
    [InlineData(ServerAppStatus.Running, LyraTone.Success)]
    [InlineData(ServerAppStatus.Stopped, LyraTone.Neutral)]
    [InlineData(ServerAppStatus.Error, LyraTone.Danger)]
    public void ServerAppsSection_GetAppStatusBadge(ServerAppStatus status, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(ServerAppsSection), "GetAppStatusBadge", status);
        Assert.Equal(expected, result);
    }

    // --- ServerApacheSection.GetStatusBadge ---

    [Theory]
    [InlineData(true, LyraTone.Success)]
    [InlineData(false, LyraTone.Danger)]
    public void ServerApacheSection_GetStatusBadge(bool isRunning, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(ServerApacheSection), "GetStatusBadge", isRunning);
        Assert.Equal(expected, result);
    }

    // --- ModuleLinksTab.GetTypeBadge ---
    // Source: Docker => Primary, Apache => Warning, Certbot => Success, _ => Light

    [Theory]
    [InlineData(ModuleLinkType.Docker, LyraTone.Accent)]
    [InlineData(ModuleLinkType.Apache, LyraTone.Warning)]
    [InlineData(ModuleLinkType.Certbot, LyraTone.Success)]
    public void ModuleLinksTab_GetTypeBadge(ModuleLinkType type, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(ModuleLinksTab), "GetTypeBadge", type);
        Assert.Equal(expected, result);
    }

    // --- ServerPortsentrySection.GetBlockedCountBadgeStyle ---
    // Source: 0 => Success, <= 5 => Warning, _ => Danger

    [Theory]
    [InlineData(0, LyraTone.Success)]
    [InlineData(3, LyraTone.Warning)]
    [InlineData(5, LyraTone.Warning)]
    [InlineData(6, LyraTone.Danger)]
    [InlineData(50, LyraTone.Danger)]
    public void ServerPortsentrySection_GetBlockedCountBadgeStyle(int count, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(ServerPortsentrySection), "GetBlockedCountBadgeStyle", count);
        Assert.Equal(expected, result);
    }

    // --- UserEdit.GetPermissionBadgeStyle ---
    // Source: Admin => Danger, Write => Warning, _ => Info

    [Theory]
    [InlineData(Permission.Read, LyraTone.Accent)]
    [InlineData(Permission.Write, LyraTone.Warning)]
    [InlineData(Permission.Admin, LyraTone.Danger)]
    public void UserEdit_GetPermissionBadgeStyle(Permission perm, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(Aetheus.Front.Components.Users.UserEdit), "GetPermissionBadgeStyle", perm);
        Assert.Equal(expected, result);
    }

    // --- ProjectServersSection.GetTypeBadge ---
    // Source: AgentServer => Info, ExternalHost => Warning, _ => Light

    [Theory]
    [InlineData(ProjectServerType.AgentServer, LyraTone.Accent)]
    [InlineData(ProjectServerType.ExternalHost, LyraTone.Warning)]
    public void ProjectServersSection_GetTypeBadge(ProjectServerType type, LyraTone expected)
    {
        var result = InvokePrivateStatic(typeof(Aetheus.Front.Components.Projects.ProjectDetailSections.ProjectServersSection), "GetTypeBadge", type);
        Assert.Equal(expected, result);
    }
}
