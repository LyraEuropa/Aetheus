// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Net;
using Aetheus.Back.Components.Git;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// A forge of bare repositories in a temporary folder, answering for <c>https://zz-forge.example</c>. Everything the backend
/// runs is real: the mirror service, its endpoint guard and the git processes. Git itself rewrites the address to a
/// <c>file://</c> one (<c>url.insteadOf</c>, in a global configuration that includes the developer's own), so the pack transport
/// is git's, and only HTTPS and DNS are out of the picture: the guard is given a public address for every host.
/// </summary>
internal static class LocalGitForge
{
    public const string BaseUrl = "https://zz-forge.example";

    private static readonly Lazy<string> Folder = new(Start);

    public static string Url(string owner, string repository) => $"{BaseUrl}/{owner}/{repository}.git";

    /// <summary>The host with the DNS half of the endpoint guard answered for the forge. <paramref name="beforeNetwork"/> is awaited
    /// at each of those answers, which come right before every git command that reaches a remote.</summary>
    public static WebApplicationFactory<Program> Serve(
        AetheusWebApplicationFactory factory, Action<IServiceCollection>? configure = null, Func<Task>? beforeNetwork = null)
    {
        _ = Folder.Value;
        return factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ExternalGitEndpointGuard>();
            services.AddSingleton(new ExternalGitEndpointGuard(new GitLightOptions(), async (_, _) =>
            {
                if (beforeNetwork is not null) await beforeNetwork();
                return [IPAddress.Parse("93.184.216.34")];
            }));
            configure?.Invoke(services);
        }));
    }

    /// <summary>Publishes a repository with one commit on each branch, the first one being its default branch.</summary>
    public static string Publish(string owner, string repository, params string[] branches)
    {
        var work = Directory.CreateTempSubdirectory("aetheus-forge-work-").FullName;
        Git(work, "init", "--quiet", $"--initial-branch={branches[0]}");
        foreach (var branch in branches)
        {
            if (branch != branches[0]) Git(work, "switch", "--quiet", "-c", branch);
            File.WriteAllText(Path.Combine(work, "README"), $"{owner}/{repository} {branch}");
            Git(work, "add", "README");
            Git(work, "-c", "user.name=Test", "-c", "user.email=test@example.test", "commit", "--quiet", "--no-verify", "-m", branch);
        }
        Git(work, "switch", "--quiet", branches[0]);
        var target = PathOf(owner, repository);
        Git(work, "clone", "--quiet", "--bare", work, target);
        Remove(work);
        return target;
    }

    public static void PublishEmpty(string owner, string repository)
    {
        var target = PathOf(owner, repository);
        Directory.CreateDirectory(target);
        Git(target, "init", "--quiet", "--bare", "--initial-branch=main");
    }

    /// <summary>A repository whose branches are listed and whose content cannot be sent: one of its objects is gone.</summary>
    public static void PublishBroken(string owner, string repository, string branch)
    {
        var target = Publish(owner, repository, branch);
        var blob = Git(target, "rev-parse", $"{branch}:README");
        var file = Path.Combine(target, "objects", blob[..2], blob[2..]);
        File.SetAttributes(file, FileAttributes.Normal);
        File.Delete(file);
    }

    public static string Git(string directory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        GitRepositoryEnvironment.Neutralize(startInfo.Environment);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} exited {process.ExitCode} in {directory}");
        return output;
    }

    private static string PathOf(string owner, string repository) => Path.Combine(Folder.Value, owner, $"{repository}.git");

    private static void Remove(string folder)
    {
        GitProcessRunner.ClearReadOnlyAttributes(folder);
        Directory.Delete(folder, recursive: true);
    }

    private static string Start()
    {
        var root = Directory.CreateTempSubdirectory("aetheus-forge-").FullName;
        var configuration = Path.Combine(root, "forge.gitconfig");
        File.WriteAllText(configuration,
            "[include]\n\tpath = ~/.gitconfig\n"
            + $"[url \"{new Uri(root).AbsoluteUri}/\"]\n\tinsteadOf = {BaseUrl}/\n");
        // Read by every git child of this test process; only the addresses of the forge are rewritten.
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", configuration);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Remove(root);
        return root;
    }
}
