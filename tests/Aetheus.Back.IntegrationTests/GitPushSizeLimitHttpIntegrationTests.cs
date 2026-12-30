// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Data;
using Aetheus.Shared.Components.Git;
using Aetheus.Shared.Components.Projects;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// A push over the limit of a hosted repository: the real <c>git</c> client against the real host over HTTP, with the
/// limit set to 1 MiB. Both ways git sends a push: chunked, so the size is met while git reads it, and with an announced
/// <c>Content-Length</c> (<c>http.postBuffer</c> over the pack), and a push from a shallow clone. Not covered: the Apache in front of the production API.
/// </summary>
public sealed class GitPushSizeLimitHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task APushOverTheLimit_IsRefusedWithItsReason_AndLeavesTheRepositoryUntouched(
        bool announcesItsSize, bool fromAShallowClone)
    {
        var work = Directory.CreateTempSubdirectory("aetheus-push-limit-").FullName;
        await using var host = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await using var factory = host.WithWebHostBuilder(builder =>
            builder.UseSetting("GitLight:MaximumPushBytes", (1024 * 1024).ToString(CultureInfo.InvariantCulture)));
        factory.UseKestrel(0);
        factory.StartServer();
        try
        {
            var repository = await CreateRepositoryAsync(factory);
            var url = new Uri(factory.ClientOptions.BaseAddress, $"git/{repository.ProjectId}/{repository.Slug}.git").ToString();
            string path;
            await using (var scope = factory.Services.CreateAsyncScope())
                path = scope.ServiceProvider.GetRequiredService<IGitLightService>()
                    .ResolveDiskPath(repository.ProjectId, repository.Slug);
            // index-pack writes the pack in git's quarantine folder, as for any large push.
            await GitAsync(path, work, "config", "receive.unpackLimit", "1");

            var source = Path.Combine(work, "source");
            Directory.CreateDirectory(source);
            await GitAsync(source, work, "init", "--quiet", "--initial-branch=main");
            await CommitAsync(source, work, "small", 1024);
            var accepted = await CommitAsync(source, work, "small-too", 1024);
            string[] push = ["push", url, "main"];
            if (announcesItsSize) push = ["-c", "http.postBuffer=16777216", .. push];
            var first = await RunGitAsync(source, work, push);
            Assert.True(first.ExitCode == 0, first.Error);
            if (fromAShallowClone)
            {
                // Such a push starts with "shallow <commit>" packets, before the one that holds git's capabilities.
                source = Path.Combine(work, "shallow");
                await GitAsync(work, work, "clone", "--quiet", "--depth", "1", url, source);
                Assert.Equal("true", await GitAsync(source, work, "rev-parse", "--is-shallow-repository"));
            }
            var pushedAt = await LastPushAtAsync(factory, repository.Id);
            var filesBefore = ObjectFiles(path);

            var refused = await CommitAsync(source, work, "large", 2 * 1024 * 1024);
            var trace = Path.Combine(work, "curl.trace");
            var mark = host.Warnings.Mark();
            var second = await RunGitAsync(source, work, push, trace);

            Assert.NotEqual(0, second.ExitCode);
            Assert.Contains("remote: This push is larger than 1 MiB, the most this server accepts in one push. Nothing was written.", second.Error, StringComparison.Ordinal);
            Assert.Contains("remote: Push the history in several pieces, oldest first:", second.Error, StringComparison.Ordinal);
            Assert.Contains("error: remote unpack failed: push larger than 1 MiB", second.Error, StringComparison.Ordinal);
            Assert.Contains("[remote rejected] main -> main (push larger than 1 MiB)", second.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("RPC failed", second.Error, StringComparison.Ordinal);
            var sent = await File.ReadAllTextAsync(trace, Ct);
            Assert.Equal(!announcesItsSize, sent.Contains("Transfer-Encoding: chunked", StringComparison.Ordinal));

            Assert.Equal(accepted, await GitAsync(path, work, "rev-parse", "refs/heads/main"));
            Assert.NotEqual(0, (await RunGitAsync(path, work, ["cat-file", "-e", refused])).ExitCode);
            // Neither an object nor anything of the quarantine folder stays.
            Assert.Equal(filesBefore, ObjectFiles(path));
            Assert.Equal(pushedAt, await LastPushAtAsync(factory, repository.Id));
            Assert.Empty(host.Warnings.Since(mark));
        }
        finally
        {
            GitProcessRunner.ClearReadOnlyAttributes(work);
            Directory.Delete(work, recursive: true);
        }
    }

    private static async Task<GitLightRepoDto> CreateRepositoryAsync(WebApplicationFactory<Program> factory)
    {
        using var admin = factory.CreateClient();
        IntegrationAuth.SetBearer(admin, await IntegrationAuth.LoginAsAdminAsync(admin, Ct));
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var project = await PipelineLaunchScenario.PostAsync<ProjectDto>(admin, "/api/projects", new CreateProjectRequest
        {
            Name = $"zz-push-{suffix}",
            Description = "a project whose repository refuses a large push"
        });
        return await PipelineLaunchScenario.PostAsync<GitLightRepoDto>(admin, "/api/git/repos", new CreateGitLightRepoRequest
        {
            ProjectId = project.Id,
            Name = $"zz-push-{suffix}",
            DefaultBranch = "main"
        });
    }

    private static async Task<DateTime?> LastPushAtAsync(WebApplicationFactory<Program> factory, int repositoryId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.GitInternalRepos.Where(row => row.Id == repositoryId).Select(row => row.LastPushAt).SingleAsync(Ct);
    }

    private static string[] ObjectFiles(string repositoryPath) =>
        [.. Directory.EnumerateFileSystemEntries(Path.Combine(repositoryPath, "objects"), "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)];

    // Random bytes: git cannot compress them under the limit.
    private static async Task<string> CommitAsync(string source, string work, string name, int bytes)
    {
        await File.WriteAllBytesAsync(Path.Combine(source, name), RandomNumberGenerator.GetBytes(bytes), Ct);
        await GitAsync(source, work, "add", name);
        await GitAsync(source, work, "-c", "user.name=Test", "-c", "user.email=test@example.test", "commit", "--quiet", "--no-verify", "-m", name);
        return await GitAsync(source, work, "rev-parse", "HEAD");
    }

    private static async Task<string> GitAsync(string directory, string work, params string[] arguments)
    {
        var result = await RunGitAsync(directory, work, arguments);
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)}: {result.Error}");
        return result.Output;
    }

    /// <summary>git with none of this machine's configuration or credential helpers, signed in as the seeded
    /// administrator by a header.</summary>
    private static async Task<(int ExitCode, string Output, string Error)> RunGitAsync(
        string directory, string work, string[] arguments, string? curlTrace = null)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        GitRepositoryEnvironment.Neutralize(start.Environment);
        var configuration = Path.Combine(work, "gitconfig");
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{IntegrationAuth.AdminEmail}:{IntegrationAuth.AdminPassword}"));
        await File.WriteAllTextAsync(
            configuration, $"[credential]\n\thelper =\n[http]\n\textraHeader = Authorization: Basic {basic}\n", Ct);
        start.Environment["GIT_CONFIG_GLOBAL"] = configuration;
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["LC_ALL"] = "C";
        if (curlTrace is not null)
        {
            start.Environment["GIT_TRACE_CURL"] = curlTrace;
            start.Environment["GIT_TRACE_CURL_NO_DATA"] = "1";
        }

        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start.");
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        return (process.ExitCode, (await output).Trim(), await error);
    }
}
