// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// The images a production deployment publishes for the QA of the next release (<c>application-deploy-prod-core</c>, stage Save
/// release images). D22-4: a Compose file kept in a subfolder of the release published none, as the step looked for the
/// <c>.release-info</c> in that subfolder only. The step's own shell runs on a real POSIX sh, with a <c>docker</c> that plays one
/// container and records its arguments: it proves what the step decides, not a real <c>docker save</c>.
/// </summary>
public sealed class SaveReleaseImagesTests : IDisposable
{
    private const string Commit = "1111111111111111111111111111111111111111";
    private const string OtherCommit = "2222222222222222222222222222222222222222";
    private const string Release = "releases/20261221-a1b2c3";
    private const string Image = "sha256:0123456789abcdef";

    private const string FakeDocker = """
        #!/bin/sh
        printf '%s\n' "$*" >> "$FAKE_DOCKER_LOG"
        case "$1" in
          ps) echo c0ffee ;;
          inspect)
            case "$3" in
              *working_dir*) echo "$FAKE_WORKDIR" ;;
              *compose.service*) echo back ;;
              *.Image*) echo "$FAKE_IMAGE" ;;
            esac ;;
          save) echo archive ;;
        esac
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("save-release-images-").FullName;

    public void Dispose() => TestDirectories.Delete(_root);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.ReplaceLineEndings("\n"), new UTF8Encoding(false));
    }

    private static string PosixShell() =>
        new[] { "/bin/sh", @"C:\Program Files\Git\usr\bin\sh.exe", @"C:\Program Files\Git\bin\sh.exe" }.FirstOrDefault(File.Exists)
        ?? throw new InvalidOperationException("No POSIX sh was found: the shell the template ships cannot be run.");

    private async Task<(int ExitCode, string Output, string Errors)> SaveAsync(string composeDirectory, string releaseInfoIn, string commit)
    {
        var template = YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(
            DeliveryTemplateCatalog.ReadResource("generic/application-deploy-prod-core-v1.yaml"))!;
        var shell = YamlParsingHelper.FlattenJobs(template).SelectMany(stage => stage.Steps)
            .Single(step => step.Name == "Save the images the deployed release runs").Shell!;
        Write("step.sh", shell.Replace("$(APPLICATION_CANDIDATE_VERSION)", "1.4.0", StringComparison.Ordinal));
        Write("fakebin/docker", FakeDocker);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(_root, "fakebin", "docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Write(".pipeline-artifacts/source-commit", Commit + "\n");
        Write(releaseInfoIn + "/.release-info", $"APP_VERSION=1.4.0\nSOURCE_COMMIT={commit}\nBUILT_SERVICES=back \n");
        var workingDirectory = Directory.CreateDirectory(Path.Combine(_root, composeDirectory)).FullName;

        var start = new ProcessStartInfo(PosixShell())
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("step.sh");
        start.Environment["PATH"] = Path.Combine(_root, "fakebin") + Path.PathSeparator + Path.GetDirectoryName(start.FileName)
            + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        start.Environment["COMPOSE_PROJECT"] = "atlas-prod";
        start.Environment["FAKE_DOCKER_LOG"] = Path.Combine(_root, "docker.log").Replace('\\', '/');
        start.Environment["FAKE_WORKDIR"] = workingDirectory.Replace('\\', '/');
        start.Environment["FAKE_IMAGE"] = Image;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var errors = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        return (process.ExitCode, await output, await errors);
    }

    [Theory]
    [InlineData(Release)]
    [InlineData(Release + "/deploy/compose")]
    public async Task The_images_are_saved_wherever_the_compose_file_sits_in_the_release(string composeDirectory)
    {
        var (exitCode, output, errors) = await SaveAsync(composeDirectory, releaseInfoIn: Release, Commit);

        Assert.True(exitCode == 0, errors);
        Assert.Contains("setvariable name=APPLICATION_RELEASE_IMAGES_SAVED]true", output, StringComparison.Ordinal);
        Assert.Contains($"save {Image}", await File.ReadAllTextAsync(Path.Combine(_root, "docker.log"), Ct), StringComparison.Ordinal);
        Assert.Equal(Commit, (await File.ReadAllTextAsync(Path.Combine(_root, ".pipeline-release-images", "source-commit"), Ct)).Trim());
        Assert.True(File.Exists(Path.Combine(_root, ".pipeline-release-images", "back.tar.gz")));
    }

    [Theory]
    [InlineData(Release, OtherCommit, "runs commit " + OtherCommit)]
    [InlineData("releases", Commit, "was not started from a release directory")]
    [InlineData(".", Commit, "was not started from a release directory")]
    public async Task Another_commit_or_a_file_outside_the_release_publishes_nothing(string releaseInfoIn, string commit, string reason)
    {
        var (exitCode, output, errors) = await SaveAsync(Release + "/deploy/compose", releaseInfoIn, commit);

        Assert.True(exitCode == 0, errors);
        Assert.Contains(reason, errors, StringComparison.Ordinal);
        Assert.Contains("setvariable name=APPLICATION_RELEASE_IMAGES_SAVED]false", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, ".pipeline-release-images")));
    }
}
