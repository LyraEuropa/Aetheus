// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>ORG25-1: the rows every list of the site shows, all carrying the tenant's marker in the text the list returns.</summary>
internal static class OrganizationSelectionSeed
{
    /// <summary>The header carrying the organization the site is limited to.</summary>
    public static HttpClient Choosing(this HttpClient client, int? organizationId)
    {
        client.DefaultRequestHeaders.Remove(OrganizationSelectionContract.HeaderName);
        if (organizationId is { } chosen)
            client.DefaultRequestHeaders.Add(OrganizationSelectionContract.HeaderName, chosen.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return client;
    }

    /// <summary>Adds to <paramref name="tenant"/> one row of every kind a list shows, and a notification for each recipient.</summary>
    public static async Task AddListedRowsAsync(IServiceProvider services, RbacAuditSeed.Tenant tenant, params int[] recipientUserIds)
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        var marker = tenant.Marker;
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var profile = new AiRunnerProfile
        {
            OrganizationId = tenant.OrganizationId,
            Name = $"{marker}-profile",
            Provider = "anthropic",
            Model = "claude-sonnet-5-5",
            BaseUrl = "https://api.anthropic.com",
            CreatedAt = now,
            UpdatedAt = now
        };
        var run = new PipelineRun { PipelineId = tenant.PipelineId, Status = PipelineStatus.WaitingForApproval, StartedAt = now, BranchName = marker, BuildNumber = 1 };
        var suite = new TestSuite { ProjectId = tenant.ProjectId, Name = $"{marker}-suite", CreatedAt = now, UpdatedAt = now };
        db.AddRange(
            profile, run, suite,
            new AgentPool { OrganizationId = tenant.OrganizationId, Name = $"{marker}-pool", CreatedAt = now, UpdatedAt = now },
            new PluginRegistration { OrganizationId = tenant.OrganizationId, Name = $"{marker}-plugin", Author = marker, Version = "1.0", CreatedAt = now, UpdatedAt = now },
            new PipelineTemplate { OrganizationId = tenant.OrganizationId, Name = $"{marker}-template", Category = "CI", CreatedAt = now, UpdatedAt = now },
            new SystemLogExclusionRule { OrganizationId = tenant.OrganizationId, Pattern = marker, Category = marker, CreatedAt = now, UpdatedAt = now },
            new Release { ProjectId = tenant.ProjectId, Version = $"{marker}-1.0", BranchName = marker, DetectedAt = now },
            new AlertRule { ServerId = tenant.ServerId, Name = $"{marker}-rule", CreatedAt = now, UpdatedAt = now },
            new GitConnection { ProjectId = tenant.ProjectId, OwnerOrGroup = marker, RepositoryName = $"{marker}-remote", CreatedAt = now, UpdatedAt = now },
            new GitInternalRepo { ProjectId = tenant.ProjectId, Name = $"{marker}-repo", Slug = $"{marker}-repo", CreatedAt = now, UpdatedAt = now },
            new PackageFeed { ProjectId = tenant.ProjectId, Name = $"{marker}-feed", UpstreamUrl = "https://feed.test", CreatedAt = now, UpdatedAt = now },
            new MonitoredApp { ProjectId = tenant.ProjectId, ServerId = tenant.ServerId, Name = $"{marker}-app" },
            new ServiceConnection { ProjectId = tenant.ProjectId, Name = $"{marker}-connection", EncryptedPayload = "x", CreatedAt = now, UpdatedAt = now },
            new WorkItem { ProjectId = tenant.ProjectId, Title = $"{marker}-item", CreatedAt = now, UpdatedAt = now },
            new ServerTask { ServerId = tenant.ServerId, Name = $"{marker}-task", Command = "echo", CreatedAt = now });
        await db.SaveChangesAsync(ct);
        await AddDetailRowsAsync(db, tenant, now, ct);

        var definition = new AiTaskDefinition
        {
            ProfileId = profile.Id,
            ProjectId = tenant.ProjectId,
            Name = $"{marker}-ai",
            PromptTemplate = "review",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.AddRange(
            definition,
            new PipelineApproval { PipelineRunId = run.Id, StageName = $"{marker}-stage", EnvironmentId = tenant.EnvironmentId, RequestedAt = now },
            new BackupPolicy { ProjectId = tenant.ProjectId, ServerId = tenant.ServerId, Name = $"{marker}-backup" });
        foreach (var userId in recipientUserIds)
        {
            db.NotificationDeliveries.Add(new NotificationDelivery
            {
                RecipientUserId = userId,
                EventType = marker,
                Subject = $"{marker}-notification",
                PayloadJson = $$"""{"ProjectId":{{tenant.ProjectId}},"PipelineName":"{{marker}}"}""",
                CreatedAt = now
            });
            db.ProjectSubscriptions.Add(new ProjectSubscription { UserId = userId, ProjectId = tenant.ProjectId, CreatedAt = now });
            db.UserPipelineNotificationPreferences.Add(new UserPipelineNotificationPreference
            {
                UserId = userId,
                PipelineId = tenant.PipelineId,
                EventType = NotificationEventTypes.PipelineFailed,
                IsEnabled = true
            });
            db.PipelineFavorites.Add(new PipelineFavorite { UserId = userId, PipelineId = tenant.PipelineId });
        }
        await db.SaveChangesAsync(ct);
        db.AiRunResults.Add(new AiRunResult
        {
            ServerTaskId = await db.Tasks.Where(task => task.ServerId == tenant.ServerId).Select(task => task.Id).FirstAsync(ct),
            AiTaskDefinitionId = definition.Id,
            ProfileName = $"{marker}-profile",
            ReportMarkdown = marker,
            Succeeded = true,
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>What the lists of values, the quality pages, the vulnerability watch and the mail directory read.</summary>
    private static async Task AddDetailRowsAsync(AppDbContext db, RbacAuditSeed.Tenant tenant, DateTime now, CancellationToken ct)
    {
        var marker = tenant.Marker;
        var server = await db.Servers.SingleAsync(row => row.Id == tenant.ServerId, ct);
        server.OsDescription = marker;
        var advisory = new VulnerabilityAdvisory { Source = "zz", ExternalId = $"{marker}-advisory", Severity = AnalysisSeverity.High, ModifiedAt = now };
        var branch = await db.GitInternalRepos.SingleAsync(row => row.ProjectId == tenant.ProjectId, ct);
        branch.DefaultBranch = marker;
        db.AddRange(
            advisory,
            new Role { OrganizationId = tenant.OrganizationId, Name = $"{marker}-role", CreatedAt = now, UpdatedAt = now },
            new RegistrationToken { OrganizationId = tenant.OrganizationId, Token = $"{marker}-not-a-token", CreatedAt = now, ExpiresAt = now.AddHours(1) },
            new VariableLibraryEntry { VariableLibraryId = tenant.LibraryId, Key = $"{marker}-key", Value = "x" },
            new Server
            {
                OrganizationId = tenant.OrganizationId,
                Name = $"{marker}-retired",
                Hostname = $"{marker}-retired.test",
                CreatedAt = now,
                UpdatedAt = now,
                DeletedAt = now
            },
            new Pipeline
            {
                ProjectId = tenant.ProjectId,
                Name = $"{marker}-scheduled",
                YamlDefinition = $"name: scheduled\ntrigger: schedule\nschedule: \"0 0 3 * * *\"\nvariable_libraries:\n  - {tenant.SharedName}\nvaults:\n  - {tenant.SharedName}\nstages: []",
                TriggerType = PipelineTriggerType.Schedule,
                TemplateReferenceName = $"{marker}-template",
                TemplateReferenceVersion = 1,
                CreatedByUsername = "admin"
            },
            new AnalysisReport
            {
                OrganizationId = tenant.OrganizationId,
                ProjectId = tenant.ProjectId,
                ScannerKey = marker,
                ScannerName = marker,
                StartedAt = now,
                CompletedAt = now,
                CreatedAt = now
            },
            new MailDomain
            {
                ServerId = tenant.ServerId,
                Name = $"{marker}.test",
                CreatedAt = now,
                Accounts = [new MailAccount { Email = $"zz@{marker}.test", CreatedAt = now }]
            },
            new ServerHostInventory { ServerId = tenant.ServerId, OsId = "debian", OsVersionId = "12", PackageCount = 1, Fingerprint = marker, ReportedAt = now });
        await db.SaveChangesAsync(ct);
        db.AddRange(
            new VulnerabilityMatch
            {
                OrganizationId = tenant.OrganizationId,
                ProjectId = tenant.ProjectId,
                AdvisoryId = advisory.Id,
                Ecosystem = "nuget",
                PackageName = $"{marker}-package",
                Version = "1.0",
                FirstMatchedAt = now
            },
            new ServerVulnerabilityFinding
            {
                ServerId = tenant.ServerId,
                AdvisoryId = advisory.Id,
                Ecosystem = "Debian:12",
                PackageName = $"{marker}-package",
                InstalledVersion = "1.0",
                FirstMatchedAt = now
            });
        await db.SaveChangesAsync(ct);
    }
}
