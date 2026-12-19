// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using NSubstitute;
using Environment = Aetheus.Back.Data.Entities.Environment;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// Recette R-74 (ADR-058) on the real host and PostgreSQL: a confirmed deletion answers at once (202) and the project is
/// « being deleted » for every reader while the work runs in the background; a second deletion, a new server task and an
/// edit are refused (409); the background waits for the server task, then removes the project and its data. A failure
/// in the middle of the deletion rolls everything back and puts the project back as it was, with the reason; a deletion
/// whose backend stopped is ended by the recovery sweep. Only the agent is played by the test (the task log lines).
/// </summary>
public sealed class ProjectDeletionInBackgroundHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const string Capabilities = "{\"software\":[\"project.resources\",\"apache.manage\",\"certbot.manage\"]}";
    private const string ComposeProject = "fondeo-prod";
    private const string StarterCategory = "Aetheus.Back.Components.Projects.ProjectDeletionStarter";
    private const string RefusalCategory = "Aetheus.Back.Middleware.RequestErrorLoggingMiddleware";

    /// <summary>Keeps a category the test provokes on purpose out of the console output. The recorder of the host
    /// (<see cref="AetheusWebApplicationFactory.Warnings"/>) still receives every line, and the test asserts it.</summary>
    private static void QuietConsoleFor(IWebHostBuilder builder, string category) =>
        builder.ConfigureLogging(logging => logging.AddFilter<ConsoleLoggerProvider>(category, LogLevel.None));

    [Fact]
    public async Task Delete_AnswersAtOnce_TheProjectIsBeingDeleted_ASecondDeleteIsRefused_ThenTheBackgroundRemovesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        // The three 409 refusals below are provoked on purpose: the host still logs them at Warning, the recorder captures
        // them and the test asserts them, so none reaches the console output.
        await using var root = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await using var factory = root.WithWebHostBuilder(builder => QuietConsoleFor(builder, RefusalCategory));
        var seeded = await SeedAsync(factory, withServer: true, ct);
        var mark = root.Warnings.Mark();
        using var client = await AdminClientAsync(factory, ct);
        var project = $"/api/projects/{seeded.ProjectId}";
        var discovery = Assert.Single(await PostAsync<List<ProjectServerResourceTaskDto>>(client, $"{project}/deletion/discovery", ct));

        // The discovery has not answered yet: the background waits for it, so what the request did is visible alone.
        using var accepted = await client.DeleteAsync($"{project}?serverTaskIds={discovery.TaskId}", ct);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var deleting = await client.GetFromJsonAsync<ProjectDetailDto>(project, IntegrationJsonOptions.Default, ct);
        Assert.NotNull(deleting!.DeletionStartedAt);
        Assert.Null(deleting.DeletionFailure);
        var listed = await client.GetFromJsonAsync<PaginatedResult<ProjectDto>>("/api/projects?pageSize=200", IntegrationJsonOptions.Default, ct);
        Assert.NotNull(Assert.Single(listed!.Items, item => item.Id == seeded.ProjectId).DeletionStartedAt);
        Assert.True(await LibraryExistsAsync(factory, seeded.LibraryId, ct));

        // A second deletion, a new server task and an edit are refused while it runs.
        using var second = await client.DeleteAsync($"{project}?serverTaskIds={discovery.TaskId}", ct);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal(ProjectDeletionErrorCodes.InProgress,
            (await second.Content.ReadFromJsonAsync<ApiError>(IntegrationJsonOptions.Default, ct))!.Code);
        using var rediscovery = await client.PostAsync($"{project}/deletion/discovery", null, ct);
        Assert.Equal(HttpStatusCode.Conflict, rediscovery.StatusCode);
        using var edit = await client.PutAsJsonAsync($"{project}/default-branch",
            new SetProjectDefaultBranchRequest { Branch = "main" }, IntegrationJsonOptions.Default, ct);
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);

        // The agent answers that nothing of the project is on the server: the background goes on and deletes.
        await AgentPrintsAsync(factory, discovery.TaskId, ct);
        await factory.Services.GetRequiredService<ProjectDeletionTracker>().WhenIdleAsync();

        using var gone = await client.GetAsync(project, ct);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.False(await LibraryExistsAsync(factory, seeded.LibraryId, ct));
        Assert.Equal(["DeletionStarted", "Deleted"], await AuditedAsync(factory, seeded.ProjectId, ct));

        // The only lines of the deletion at Warning or above are the three refusals the test provoked.
        var refusals = root.Warnings.Since(mark).Where(line => line.Contains(RefusalCategory, StringComparison.Ordinal)).ToList();
        Assert.Equal(3, refusals.Count);
        Assert.Contains(refusals, line => line.Contains($"HTTP 409 for DELETE {project}:", StringComparison.Ordinal));
        Assert.Contains(refusals, line => line.Contains($"HTTP 409 for POST {project}/deletion/discovery:", StringComparison.Ordinal));
        Assert.Contains(refusals, line => line.Contains($"HTTP 409 for PUT {project}/default-branch:", StringComparison.Ordinal));
        Assert.DoesNotContain(root.Warnings.Since(mark), line => line.Contains(StarterCategory, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailureInTheMiddleOfTheDeletion_RollsBack_AndPutsTheProjectBackAsItWas_WithTheReason()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var root = new AetheusWebApplicationFactory(fixture.ConnectionString);
        // The failure is simulated on purpose: the production Error log is captured by the recorder and asserted below, so
        // it never reaches the console output (the production level is not lowered).
        await using var factory = root.WithWebHostBuilder(builder =>
        {
            QuietConsoleFor(builder, StarterCategory);
            builder.ConfigureTestServices(services =>
                services.AddScoped<IProjectDeletionRepository>(provider =>
                    new AfterDeleteRepository(new ProjectDeletionRepository(provider.GetRequiredService<AppDbContext>()),
                        _ => throw new InvalidOperationException("Simulated database failure after the rows were deleted."))));
        });
        var seeded = await SeedAsync(factory, withServer: false, ct);
        var mark = root.Warnings.Mark();
        using var client = await AdminClientAsync(factory, ct);
        var project = $"/api/projects/{seeded.ProjectId}";

        using var accepted = await client.DeleteAsync(project, ct);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        await factory.Services.GetRequiredService<ProjectDeletionTracker>().WhenIdleAsync();

        // Every row the deletion removed before failing is back: never a half deletion.
        var back = await client.GetFromJsonAsync<ProjectDetailDto>(project, IntegrationJsonOptions.Default, ct);
        Assert.Null(back!.DeletionStartedAt);
        Assert.Null(back.DeletionRequestedAt);
        Assert.Equal("The deletion failed unexpectedly. The project's data is intact; the system log says why.", back.DeletionFailure);
        Assert.True(await LibraryExistsAsync(factory, seeded.LibraryId, ct));
        Assert.True(await EnvironmentExistsAsync(factory, seeded.EnvironmentId, ct));
        Assert.Equal(["DeletionStarted", "DeletionFailed"], await AuditedAsync(factory, seeded.ProjectId, ct));

        // The failure was logged once, at Error, with its exception: the system log holds what the user is not shown.
        var logged = Assert.Single(root.Warnings.Since(mark), line => line.Contains(StarterCategory, StringComparison.Ordinal));
        Assert.Equal($"Error {StarterCategory}: Background deletion of project {seeded.ProjectId} (Fondeo) failed; the project is kept"
            + " | InvalidOperationException: Simulated database failure after the rows were deleted.", logged);

        // Back to normal: it can be changed and deleted again.
        using var edit = await client.PutAsJsonAsync($"{project}/default-branch",
            new SetProjectDefaultBranchRequest { Branch = "main" }, IntegrationJsonOptions.Default, ct);
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
    }

    [Fact]
    public async Task AHostShutdownInTheMiddleOfTheTransaction_RollsBackWithoutAnyErrorLine_AndTheProjectIsBackAsItWas()
    {
        var ct = TestContext.Current.CancellationToken;
        var inTransaction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WarningLogRecorder warnings;
        Seeded seeded;
        await using (var root = new AetheusWebApplicationFactory(fixture.ConnectionString))
        {
            warnings = root.Warnings;
            await using var factory = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddScoped<IProjectDeletionRepository>(provider =>
                {
                    var db = provider.GetRequiredService<AppDbContext>();
                    // The rows are deleted inside the transaction, then a statement is still running when the host stops.
                    return new AfterDeleteRepository(new ProjectDeletionRepository(db), async token =>
                    {
                        inTransaction.SetResult();
                        await db.Database.ExecuteSqlRawAsync("select pg_sleep(120)", token);
                    });
                })));
            seeded = await SeedAsync(factory, withServer: false, ct);
            using var client = await AdminClientAsync(factory, ct);
            using var accepted = await client.DeleteAsync($"/api/projects/{seeded.ProjectId}", ct);
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            await inTransaction.Task.WaitAsync(ct);
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            // Disposing the host stops it: ApplicationStopping cancels the deletion, the shutdown waiter lets it end.
            await factory.DisposeAsync();
        }

        // Neither the deletion nor Entity Framework logged a failure or a warning for a stop the host asked for.
        Assert.DoesNotContain(warnings.Since(0), line => line.Contains(StarterCategory, StringComparison.Ordinal)
            || line.Contains("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings.Since(0), line => line.StartsWith("Error", StringComparison.Ordinal));

        // The transaction never committed: the project is back as it was, with the reason, and nothing was removed.
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(fixture.ConnectionString).Options;
        await using var verify = new AppDbContext(options);
        var project = await verify.Projects.AsNoTracking().SingleAsync(item => item.Id == seeded.ProjectId, ct);
        Assert.Null(project.DeletionStartedAt);
        Assert.Null(project.DeletionRequestedAt);
        Assert.Equal("The backend stopped before the deletion ended. The project's data is intact; delete it again.", project.DeletionFailure);
        Assert.True(await verify.VariableLibraries.AnyAsync(library => library.Id == seeded.LibraryId, ct));
        Assert.True(await verify.Environments.AnyAsync(environment => environment.Id == seeded.EnvironmentId, ct));
    }

    [Fact]
    public async Task ADeletionWhoseBackendStopped_IsEndedByTheRecoverySweep_AndTheProjectIsBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var seeded = await SeedAsync(factory, withServer: false, ct);
        var recentId = await SeedProjectAsync(factory, "Recent", ct);
        await MarkStartedAsync(factory, seeded.ProjectId, DateTime.UtcNow - ProjectDeletionRecoveryWorker.StaleAfter - TimeSpan.FromMinutes(1), ct);
        await MarkStartedAsync(factory, recentId, DateTime.UtcNow, ct);
        var worker = new ProjectDeletionRecoveryWorker(
            factory.Services.GetRequiredService<IServiceScopeFactory>(), factory.Services.GetRequiredService<ProjectDeletionTracker>(),
            TimeProvider.System, NullLogger<ProjectDeletionRecoveryWorker>.Instance, Substitute.For<IPostgresLeaderLease>());

        Assert.Equal(1, await worker.SweepAsync(ct));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stale = await db.Projects.AsNoTracking().SingleAsync(item => item.Id == seeded.ProjectId, ct);
        Assert.Null(stale.DeletionStartedAt);
        Assert.Equal(ProjectDeletionRecoveryWorker.StaleReason, stale.DeletionFailure);
        // A deletion that may still run is left alone.
        Assert.NotNull((await db.Projects.AsNoTracking().SingleAsync(item => item.Id == recentId, ct)).DeletionStartedAt);
    }

    private static async Task<HttpClient> AdminClientAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, CancellationToken ct)
    {
        var client = factory.CreateClient();
        IntegrationAuth.SetBearer(client, await IntegrationAuth.LoginAsAdminAsync(client, ct));
        return client;
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string url, CancellationToken ct)
    {
        using var response = await client.PostAsync(url, null, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>(IntegrationJsonOptions.Default, ct))!;
    }

    /// <summary>Plays the agent of a discovery that found nothing: its closing line and its success.</summary>
    private static async Task AgentPrintsAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, int taskId, CancellationToken ct)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.TaskLogs.Add(new TaskLog { TaskId = taskId, Message = ProjectServerResourceOutput.CompleteLine });
        (await db.Tasks.SingleAsync(task => task.Id == taskId, ct)).Status = TaskExecutionStatus.Success;
        await db.SaveChangesAsync(ct);
    }

    private static async Task<List<string>> AuditedAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, int projectId, CancellationToken ct)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs.AsNoTracking()
            .Where(line => line.EntityType == "Project" && line.EntityId == projectId && line.Action.StartsWith("Delet"))
            .OrderBy(line => line.Id).Select(line => line.Action).ToListAsync(ct);
    }

    private static async Task<bool> LibraryExistsAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, int libraryId, CancellationToken ct)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().VariableLibraries.AnyAsync(library => library.Id == libraryId, ct);
    }

    private static async Task<bool> EnvironmentExistsAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, int environmentId, CancellationToken ct)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Environments.AnyAsync(environment => environment.Id == environmentId, ct);
    }

    private static async Task MarkStartedAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, int projectId, DateTime at, CancellationToken ct)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Projects.SingleAsync(item => item.Id == projectId, ct)).DeletionStartedAt = at;
        await db.SaveChangesAsync(ct);
    }

    private static async Task<int> SeedProjectAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, string name, CancellationToken ct)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var organizationId = await db.Organizations.Where(item => item.Slug == IntegrationUsers.DefaultOrganizationSlug)
            .Select(item => item.Id).SingleAsync(ct);
        var project = new Project { Name = name, Description = "d", OrganizationId = organizationId };
        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);
        return project.Id;
    }

    /// <summary>The project « Fondeo » with its production environment and library; with <paramref name="withServer"/>,
    /// the environment is on an online server whose agent can read and remove, so a discovery is queued there.</summary>
    private static async Task<Seeded> SeedAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, bool withServer, CancellationToken ct)
    {
        var projectId = await SeedProjectAsync(factory, "Fondeo", ct);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var environment = new Environment { Name = "prod", ProjectId = projectId };
        db.Environments.Add(environment);
        await db.SaveChangesAsync(ct);
        if (withServer)
        {
            var organizationId = await db.Projects.Where(item => item.Id == projectId).Select(item => item.OrganizationId).SingleAsync(ct);
            var server = new Server { Name = "node-fondeo", Hostname = "node-fondeo", OrganizationId = organizationId, Status = ServerStatus.Online, AgentCapabilitiesJson = Capabilities };
            db.Servers.Add(server);
            await db.SaveChangesAsync(ct);
            db.EnvironmentServers.Add(new EnvironmentServer { EnvironmentId = environment.Id, ServerId = server.Id });
        }
        var library = new VariableLibrary
        {
            Name = "fondeo.prod",
            Description = "d",
            ProjectId = projectId,
            Entries = [new VariableLibraryEntry { Key = "COMPOSE_PROJECT", Value = ComposeProject }],
        };
        db.VariableLibraries.Add(library);
        await db.SaveChangesAsync(ct);
        return new Seeded(projectId, environment.Id, library.Id);
    }

    private sealed record Seeded(int ProjectId, int EnvironmentId, int LibraryId);

    /// <summary>Runs the real deletion of the rows, inside its transaction, then runs <paramref name="afterDelete"/>
    /// (a failure as a database error would be, or a statement still running when the host stops): what the
    /// deletion removed must come back.</summary>
    private sealed class AfterDeleteRepository(ProjectDeletionRepository inner, Func<CancellationToken, Task> afterDelete) : IProjectDeletionRepository
    {
        public Task<ProjectDeletionScope?> ResolveScopeAsync(int projectId, CancellationToken ct = default) => inner.ResolveScopeAsync(projectId, ct);
        public Task<int> CountActiveRunsAsync(ProjectDeletionScope scope, CancellationToken ct = default) => inner.CountActiveRunsAsync(scope, ct);
        public Task<Dictionary<ProjectDeletionItemKind, int>> CountAsync(ProjectDeletionScope scope, CancellationToken ct = default) => inner.CountAsync(scope, ct);
        public Task<List<string>> GetArtifactFilePathsAsync(ProjectDeletionScope scope, CancellationToken ct = default) => inner.GetArtifactFilePathsAsync(scope, ct);
        public Task<List<string>> GetGitRepositorySlugsAsync(ProjectDeletionScope scope, CancellationToken ct = default) => inner.GetGitRepositorySlugsAsync(scope, ct);
        public Task<bool> MarkDeletionPendingAsync(int projectId, DateTime at, CancellationToken ct = default) => inner.MarkDeletionPendingAsync(projectId, at, ct);
        public Task<bool> TryStartDeletionAsync(int projectId, DateTime at, CancellationToken ct = default) => inner.TryStartDeletionAsync(projectId, at, ct);
        public Task<bool> IsDeletionRunningAsync(int projectId, CancellationToken ct = default) => inner.IsDeletionRunningAsync(projectId, ct);
        public Task<bool> EndDeletionAsync(int projectId, DateTime startedAt, string? failure, CancellationToken ct = default) => inner.EndDeletionAsync(projectId, startedAt, failure, ct);
        public Task<List<StaleProjectDeletion>> GetStaleDeletionsAsync(DateTime cutoff, CancellationToken ct = default) => inner.GetStaleDeletionsAsync(cutoff, ct);

        public async Task DeleteAsync(ProjectDeletionScope scope, CancellationToken ct = default)
        {
            await inner.DeleteAsync(scope, ct);
            await afterDelete(ct);
        }
    }
}
