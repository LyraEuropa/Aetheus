// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Net.Http.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Tests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The rename commands of <c>scripts/aetheus-prod.ps1</c> run for real: the script itself, in PowerShell, with a personal
/// access token, against the real backend listening on a local port and a real PostgreSQL. Every column of the renamed rows
/// is compared before and after, the ones no API returns included, and the pipeline's run stays attached. Real: script,
/// token, HTTP, validation, services, database. Not covered: a definition kept in a repository (the pipelines are stored only).
/// </summary>
public sealed class AetheusProdRenameScriptHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [PlatformFact("windows")]
    public async Task RenameCommands_ChangeOnlyTheNames_AndKeepTheHistory()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        factory.UseKestrel(0);
        factory.StartServer();
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rename");
        var runId = await FillEveryFieldAsync(factory, tenant);
        var patFile = await WritePatFileAsync(factory);
        try
        {
            var before = await SnapshotAsync(factory, tenant);

            // Dry runs first: they print the change and the database does not move.
            var projectName = $"LE {tenant.Marker[^8..]}";
            var appId = before["App.Id"]!;
            string[] project = ["project-rename", "-Project", $"{tenant.ProjectId}", "-Name", projectName];
            string[] pipeline = ["pipeline-rename", "-Pipeline", $"{tenant.PipelineId}", "-Name", "le-ci", "-Rename", "rbac=le-ci"];
            Assert.Contains("not sent", await RunScriptAsync(factory, patFile, [.. project, "-WhatIf"], 0), StringComparison.Ordinal);
            Assert.Contains("not sent", await RunScriptAsync(factory, patFile, [.. pipeline, "-WhatIf"], 0), StringComparison.Ordinal);
            Assert.Equal(before, await SnapshotAsync(factory, tenant));

            await RunScriptAsync(factory, patFile, project, 0);
            // The supervised application that carried the project's former name followed it.
            Assert.Equal(projectName, (await SnapshotAsync(factory, tenant))["App.Name"]);
            Assert.Contains($"name '{projectName}'", await RunScriptAsync(factory, patFile, ["apps", "-Project", $"{tenant.ProjectId}"], 0), StringComparison.Ordinal);
            await RunScriptAsync(factory, patFile, ["app-rename", "-App", appId, "-Name", "Chosen by the user"], 0);
            await RunScriptAsync(factory, patFile, pipeline, 0);
            await RunScriptAsync(factory, patFile, ["library-rename", "-Library", $"{tenant.LibraryId}", "-Name", $"le.{tenant.Marker}"], 0);
            await RunScriptAsync(factory, patFile, ["vault-rename", "-Vault", $"{tenant.VaultId}", "-Name", $"le.{tenant.Marker}"], 0);

            var after = await SnapshotAsync(factory, tenant);
            Assert.Equal(
                ["App.Name", "App.UpdatedAt", "Library.Name", "Library.RowVersion", "Library.UpdatedAt", "Pipeline.Name", "Pipeline.UpdatedAt",
                    "Pipeline.YamlDefinition", "Project.Name", "Project.UpdatedAt", "Vault.Name", "Vault.RowVersion", "Vault.UpdatedAt"],
                before.Keys.Where(key => before[key] != after[key]).Order(StringComparer.Ordinal));
            Assert.Equal(projectName, after["Project.Name"]);
            Assert.Equal("Chosen by the user", after["App.Name"]);
            Assert.Equal(RbacAuditSeed.PipelineYaml.Replace("name: rbac", "name: le-ci", StringComparison.Ordinal), after["Pipeline.YamlDefinition"]);

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(tenant.PipelineId, (await db.PipelineRuns.AsNoTracking().SingleAsync(run => run.Id == runId, Ct)).PipelineId);
            Assert.Equal(1, await db.VaultSecrets.CountAsync(secret => secret.VaultId == tenant.VaultId, Ct));
            Assert.Equal(1, await db.VariableLibraryEntries.CountAsync(entry => entry.VariableLibraryId == tenant.LibraryId, Ct));

            // The published package goes through the same script; its dry run and its clearing ask no registry.
            string[] library = ["project-nuget", "-Project", $"{tenant.ProjectId}"];
            Assert.Contains("packageId would be 'LyraEuropa.Documents'",
                await RunScriptAsync(factory, patFile, [.. library, "-Name", "LyraEuropa.Documents", "-WhatIf"], 0), StringComparison.Ordinal);
            Assert.Contains("no published package", await RunScriptAsync(factory, patFile, [.. library, "-Disable"], 0), StringComparison.Ordinal);

            // An unknown id and a name another project holds are refused with the argument exit code.
            await RunScriptAsync(factory, patFile, ["project-rename", "-Project", "2147483647", "-Name", "zz-unknown"], 2);
            var other = await RbacAuditSeed.SeedTenantAsync(factory.Services, "taken");
            await RunScriptAsync(factory, patFile, ["project-rename", "-Project", $"{other.ProjectId}", "-Name", projectName.ToUpperInvariant()], 2);
        }
        finally
        {
            File.Delete(patFile);
        }
    }

    /// <summary>Gives every column a rename could reset a value that is not its default.</summary>
    private static async Task<int> FillEveryFieldAsync(AetheusWebApplicationFactory factory, RbacAuditSeed.Tenant tenant)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var project = await db.Projects.SingleAsync(row => row.Id == tenant.ProjectId, Ct);
        project.Description = "Component library";
        project.RepositoryUrl = "https://example.test/team/app.git";
        project.DefaultBranch = "main";
        project.Tags = """["blazor","library"]""";
        project.ArtifactRetentionDays = 14;
        project.ArtifactLatestRetentionDays = 90;
        project.ReleaseNumberingPattern = "1.0.{n}";
        project.ReleaseCounter = 7;
        project.AppLogRetentionDays = 12;
        project.StorageBudgetMegabytes = 512;
        project.DependencyUpdatesEnabled = false;
        project.MigrationGateEnabled = true;
        var pipeline = await db.Pipelines.SingleAsync(row => row.Id == tenant.PipelineId, Ct);
        pipeline.Description = "Continuous integration";
        pipeline.SourceBranch = "main";
        pipeline.BuildCounter = 41;
        var run = new PipelineRun { PipelineId = tenant.PipelineId, Status = PipelineStatus.Success };
        db.PipelineRuns.Add(run);
        db.MonitoredApps.Add(new MonitoredApp
        {
            ProjectId = tenant.ProjectId,
            Name = project.Name,
            ProbeUrl = "https://example.test/health",
            ProbeIntervalSeconds = 120,
            ProbeTimeoutSeconds = 7,
            ExpectedStatusCode = 204,
            FailureThreshold = 4,
            RecoveryThreshold = 3,
            Enabled = false
        });
        await db.SaveChangesAsync(Ct);
        return run.Id;
    }

    private static async Task<SortedDictionary<string, string?>> SnapshotAsync(
        AetheusWebApplicationFactory factory, RbacAuditSeed.Tenant tenant)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = new (string Label, object Row)[]
        {
            ("Project", await db.Projects.SingleAsync(row => row.Id == tenant.ProjectId, Ct)),
            ("Pipeline", await db.Pipelines.SingleAsync(row => row.Id == tenant.PipelineId, Ct)),
            ("Library", await db.VariableLibraries.SingleAsync(row => row.Id == tenant.LibraryId, Ct)),
            ("Vault", await db.Vaults.SingleAsync(row => row.Id == tenant.VaultId, Ct)),
            ("App", await db.MonitoredApps.SingleAsync(row => row.ProjectId == tenant.ProjectId, Ct))
        };
        var values = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (label, row) in rows)
            foreach (var property in db.Entry(row).Properties)
                values[$"{label}.{property.Metadata.Name}"] = property.CurrentValue is DateTime time
                    ? time.ToString("O")
                    : property.CurrentValue?.ToString();
        return values;
    }

    internal static async Task<string> WritePatFileAsync(WebApplicationFactory<Program> factory)
    {
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        using var response = await admin.PostAsJsonAsync("/api/personal-access-tokens",
            new CreatePersonalAccessTokenRequest { Name = "rename-script", Scope = PatScope.ReadWrite, ExpirationDays = 1 }, Ct);
        response.EnsureSuccessStatusCode();
        var created = await response.Content.ReadFromJsonAsync<CreatedPersonalAccessTokenDto>(IntegrationJsonOptions.Default, Ct);
        var path = Path.Combine(Path.GetTempPath(), $"aetheus-rename-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, created!.PlaintextToken, Ct);
        return path;
    }

    /// <summary>Runs one command of the script against the host and requires its exit code.</summary>
    internal static async Task<string> RunScriptAsync(
        WebApplicationFactory<Program> factory, string patFile, string[] arguments, int expectedExitCode)
    {
        var startInfo = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        string[] all = ["-NoLogo", "-NoProfile", "-NonInteractive", "-File", Path.Combine(FindRepositoryRoot(), "scripts", "aetheus-prod.ps1"),
            .. arguments, "-BaseUrl", factory.ClientOptions.BaseAddress.ToString(), "-PatFile", patFile];
        foreach (var argument in all) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(Ct);
        var stderr = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        var output = await stdout + await stderr;
        Assert.True(process.ExitCode == expectedExitCode, $"{arguments[0]} exit code {process.ExitCode}, expected {expectedExitCode}:\n{output}");
        return output;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
            directory = directory.Parent;
        Assert.True(directory is not null, "No global.json found above the test binaries.");
        return directory!.FullName;
    }
}
