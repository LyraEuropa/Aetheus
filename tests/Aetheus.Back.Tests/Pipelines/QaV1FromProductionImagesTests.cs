// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// wordmorrow-qa run 4802: "Deploy V-1 baseline" rebuilt the retained V-1 from its sealed source, and the restore of that old
/// source stopped on NuGet advisories published after it was released (NU1903, NU1902 as errors). V-1 is the release
/// production runs, so the QA now starts it from the images production runs, once each built service's running production
/// container is proved to run V-1's commit, and builds V-1 from its sealed source only when that cannot be proved, saying
/// why. These tests run the template's own steps on a real POSIX shell (like <see cref="QaFailedStartStopsTheStackTests"/>),
/// with a <c>docker</c> that plays a production Compose project and records its arguments: they prove what the steps do, not
/// the real Docker daemon. Nothing asserts on the YAML text itself.
/// </summary>
public sealed class QaV1FromProductionImagesTests
{
    private const string Stack = "atlas-qa-rollback-42";
    private const string ProductionProject = "atlas-prod";
    private const string ComposeFile = "docker-compose.yml";
    private const string V1Commit = "1111111111111111111111111111111111111111";
    private const string OtherCommit = "2222222222222222222222222222222222222222";
    private const string ProductionImage = "sha256:0123456789abcdef";
    private const string WorkerImage = "sha256:00000000feedface";
    private const string DeployV1 = "Deploy V-1 baseline or attest first-release bootstrap";
    private const string RollBackToV1 = "Roll back to V-1 or attest bootstrap";
    private const string Teardown = "Destroy the disposable QA stack";

    private static readonly PipelineYamlDefinition Template = YamlParsingHelper.Deserializer
        .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource("generic/application-qa.yaml"))!;

    [Theory]
    [InlineData(DeployV1)]
    [InlineData(RollBackToV1)]
    public async Task ProductionRunsV1_V1StartsFromTheProductionImage_WithoutABuild(string step)
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: V1Commit);

        var run = await workspace.RunAsync(StepShell(step), StepEnvironment());

        Assert.True(run.ExitCode == 0, run.Errors);
        var calls = workspace.DockerCalls.ToList();
        var tag = calls.FindIndex(call => call == $"tag {ProductionImage} {Stack}-back");
        var up = calls.FindIndex(call => call.Contains(" up -d ", StringComparison.Ordinal));
        Assert.True(tag >= 0, "The production image is tagged for the stack. Calls: " + string.Join(" | ", calls));
        Assert.True(up > tag, "V-1 comes up after the tag. Calls: " + string.Join(" | ", calls));
        Assert.Contains(" up -d --no-build ", calls[up] + " ", StringComparison.Ordinal);
        Assert.DoesNotContain(calls, call => call.Contains("--build ", StringComparison.Ordinal));
        Assert.DoesNotContain("WARNING: V-1 is built", run.Errors, StringComparison.Ordinal);
        Assert.Contains($"proved to be commit {V1Commit}: nothing is rebuilt.", run.Output, StringComparison.Ordinal);
    }

    /// <summary>D22-4: Astranya keeps its Compose file in deploy/compose, so Compose labels its containers with that subfolder,
    /// while the deployment writes .release-info at the root of the release. Its V-1 was rebuilt from its sources every time.</summary>
    [Theory]
    [InlineData(DeployV1)]
    [InlineData(RollBackToV1)]
    public async Task AComposeFileInASubfolder_IsProvedByTheReleaseInfoAtTheRootOfItsRelease(string step)
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["FAKE_PROD_WORKDIR"] = workspace.InRelease("deploy/compose", releaseInfoIn: "releases/20261221-a1b2c3", V1Commit);

        var run = await workspace.RunAsync(StepShell(step), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains($"tag {ProductionImage} {Stack}-back", workspace.DockerCalls);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.Contains("--build ", StringComparison.Ordinal));
        Assert.Contains($"proved to be commit {V1Commit}: nothing is rebuilt.", run.Output, StringComparison.Ordinal);
    }

    /// <summary>The commit is still checked, and nothing outside the release directory speaks for it.</summary>
    [Theory]
    [InlineData("releases/20261221-a1b2c3", OtherCommit, "runs commit " + OtherCommit)]
    [InlineData("releases", V1Commit, "cannot be read")]
    [InlineData(".", V1Commit, "cannot be read")]
    public async Task AComposeFileInASubfolder_IsNotProvedByAnotherCommitNorByAFileOutsideItsRelease(
        string releaseInfoIn, string commit, string reason)
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["FAKE_PROD_WORKDIR"] = workspace.InRelease("deploy/compose", releaseInfoIn, commit);

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains(reason, run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("tag ", StringComparison.Ordinal));
        Assert.Contains(workspace.DockerCalls, call => call.Contains(" up -d --build ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReleaseWithoutReleaseInfo_IsProvedByTheContainerEnvironment()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["FAKE_PROD_ENV_COMMIT"] = V1Commit;

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains($"tag {ProductionImage} {Stack}-back", workspace.DockerCalls);
        Assert.Contains(workspace.DockerCalls, call => call.Contains(" up -d --no-build ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReleaseWithoutReleaseInfoNorEnvironment_IsProvedByTheRevisionLabelOfItsImage()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["FAKE_PROD_IMAGE_REVISION"] = V1Commit;

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains($"tag {ProductionImage} {Stack}-back", workspace.DockerCalls);
        Assert.Contains(workspace.DockerCalls, call => call.Contains(" up -d --no-build ", StringComparison.Ordinal));
    }

    /// <summary>O-41, wordmorrow-qa run 5098: V-1 (1.0.38) was deployed before any commit marker existed, its source no longer
    /// restores and no image was published for it. The QA cannot prove the production image, so it says exactly which images
    /// to attest, and never starts V-1 from them on its own.</summary>
    [Fact]
    public async Task AProductionContainerWithoutAnyCommitMarker_IsNotUsed_AndTheStepGivesTheAttestationToSet()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);

        var run = await workspace.RunAsync(StepShell(DeployV1), StepEnvironment());

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains("the commit the production containers of back run cannot be read", run.Errors, StringComparison.Ordinal);
        Assert.Contains($"APPLICATION_QA_V1_ATTESTED_IMAGES=commit={V1Commit},back={ProductionImage} in the library atlas.qa", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("tag ", StringComparison.Ordinal));
        Assert.Contains(workspace.DockerCalls, call => call.Contains(" up -d --build ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(DeployV1)]
    [InlineData(RollBackToV1)]
    public async Task AnAttestationOfTheExactRunningImage_StartsV1FromIt_AndTheLogSaysItWasAttested(string step)
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["APPLICATION_QA_V1_ATTESTED_IMAGES"] = $"commit={V1Commit},back={ProductionImage}";

        var run = await workspace.RunAsync(StepShell(step), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains($"tag {ProductionImage} {Stack}-back", workspace.DockerCalls);
        Assert.Contains(workspace.DockerCalls, call => call.Contains(" up -d --no-build ", StringComparison.Ordinal));
        Assert.DoesNotContain(workspace.DockerCalls, call => call.Contains("--build ", StringComparison.Ordinal));
        Assert.Contains("an attestation, not a proof by a marker", run.Errors, StringComparison.Ordinal);
        // Verifier of O-41, point 1: an attested V-1 is never announced as proved.
        Assert.DoesNotContain("proved to be commit", run.Output, StringComparison.Ordinal);
        Assert.Contains(
            $">>> V-1 runs the images of the production Compose project {ProductionProject}, attested (not proved) to be commit {V1Commit} for the services back by APPLICATION_QA_V1_ATTESTED_IMAGES; no service is proved by a commit marker: nothing is rebuilt.",
            run.Output, StringComparison.Ordinal);
    }

    /// <summary>Verifier of O-41, point 1: the run keeps, after the fact, that its V-1 was attested and not proved: Deploy V-1
    /// publishes QA_V1_EVIDENCE and QA_V1_ATTESTED_SERVICES as step outputs (stored with the step run) and a named run
    /// warning, which the control plane puts on the QA run and on the candidate that triggered it.</summary>
    [Fact]
    public async Task AnAttestedV1_IsRecordedAsAttested_InTheStepOutputsAndARunWarning()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["APPLICATION_QA_V1_ATTESTED_IMAGES"] = $"commit={V1Commit},back={ProductionImage}";

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        var outputs = Outputs(run.Output);
        Assert.Equal("production-images-attested", outputs["QA_V1_EVIDENCE"]);
        Assert.Equal("back", outputs["QA_V1_ATTESTED_SERVICES"]);
        Assert.Equal("QaV1Attested", outputs["RUN_WARNING_CODE"]);
        Assert.StartsWith($"V-1 (commit {V1Commit}) was started from production images attested by APPLICATION_QA_V1_ATTESTED_IMAGES, not proved by a commit marker, for the services back", outputs["RUN_WARNING"], StringComparison.Ordinal);
        Assert.True(outputs["RUN_WARNING"].Length <= 600, "The control plane keeps 600 characters of a run warning.");
    }

    [Fact]
    public async Task AProvedV1_IsRecordedAsProved_WithoutARunWarning()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: V1Commit);

        var run = await workspace.RunAsync(StepShell(DeployV1), StepEnvironment());

        Assert.True(run.ExitCode == 0, run.Errors);
        var outputs = Outputs(run.Output);
        Assert.Equal("production-images-proved", outputs["QA_V1_EVIDENCE"]);
        Assert.Equal("", outputs["QA_V1_ATTESTED_SERVICES"]);
        Assert.False(outputs.ContainsKey("RUN_WARNING"));
    }

    [Fact]
    public async Task AV1PartlyAttested_SaysWhichServicesAreAttestedAndWhichAreProved()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null, withWorker: true);
        var environment = StepEnvironment();
        environment["FAKE_WORKER_ENV_COMMIT"] = V1Commit;
        environment["APPLICATION_QA_V1_ATTESTED_IMAGES"] = $"commit={V1Commit},back={ProductionImage}";

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains($"tag {WorkerImage} {Stack}-worker", workspace.DockerCalls);
        Assert.Contains(
            $"attested (not proved) to be commit {V1Commit} for the services back by APPLICATION_QA_V1_ATTESTED_IMAGES; proved by a commit marker for worker: nothing is rebuilt.",
            run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("proved to be commit", run.Output, StringComparison.Ordinal);
        Assert.Equal("back", Outputs(run.Output)["QA_V1_ATTESTED_SERVICES"]);
    }

    /// <summary>Verifier of O-41, point 5: the value the step prints is the whole value to set, so copying it verbatim keeps
    /// the entries already attested for this V-1.</summary>
    [Fact]
    public async Task TheAttestationToSet_KeepsTheEntriesAlreadyAttestedForThisV1()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null, withWorker: true);
        var environment = StepEnvironment();
        environment["APPLICATION_QA_V1_ATTESTED_IMAGES"] = $"commit={V1Commit},back={ProductionImage}";

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains("the commit the production containers of worker run cannot be read", run.Errors, StringComparison.Ordinal);
        Assert.Contains($"APPLICATION_QA_V1_ATTESTED_IMAGES=commit={V1Commit},back={ProductionImage},worker={WorkerImage} in the library atlas.qa", run.Errors, StringComparison.Ordinal);
        Assert.Contains(workspace.DockerCalls, call => call.Contains(" up -d --build ", StringComparison.Ordinal));
    }

    /// <summary>Verifier of O-41, point 4: a revision label naming another commit (a base image's) neither proves nor refuses,
    /// and the step says the label names another commit instead of saying there is none.</summary>
    [Fact]
    public async Task ARevisionLabelOfAnotherCommit_WithoutAttestation_IsNamedInTheReason()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["FAKE_PROD_IMAGE_REVISION"] = OtherCommit;

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains($"the org.opencontainers.image.revision label of the image of back names commit {OtherCommit}, not V-1's", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("no org.opencontainers.image.revision label on their image", run.Errors, StringComparison.Ordinal);
        Assert.Contains($"APPLICATION_QA_V1_ATTESTED_IMAGES=commit={V1Commit},back={ProductionImage} in the library atlas.qa", run.Errors, StringComparison.Ordinal);
    }

    /// <summary>Verifier of O-41 (q41n, point 1): Docker prints <c>&lt;no value&gt;</c> for a label the image does not carry;
    /// the space was stripped before the comparison, so the reason said the label "names commit &lt;novalue&gt;". It says the
    /// label is absent.</summary>
    [Fact]
    public async Task AnImageWithoutRevisionLabel_IsSaidToCarryNone_NotToNameACommit()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["FAKE_PROD_IMAGE_REVISION"] = "<no value>";

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains("the image of back carries no org.opencontainers.image.revision label", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("novalue", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("label of the image of back names commit", run.Errors, StringComparison.Ordinal);
        Assert.Contains($"APPLICATION_QA_V1_ATTESTED_IMAGES=commit={V1Commit},back={ProductionImage} in the library atlas.qa", run.Errors, StringComparison.Ordinal);
    }

    /// <summary>Verifier of O-41 (q41n, point 2): an attested image whose revision label names another commit does carry a
    /// marker, of another commit; the per-service line says so instead of "carries no commit marker".</summary>
    [Fact]
    public async Task AnAttestedImageWithARevisionLabelOfAnotherCommit_IsNotSaidToCarryNoMarker()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["FAKE_PROD_IMAGE_REVISION"] = OtherCommit;
        environment["APPLICATION_QA_V1_ATTESTED_IMAGES"] = $"commit={V1Commit},back={ProductionImage}";

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.DoesNotContain("carries no commit marker;", run.Errors, StringComparison.Ordinal);
        Assert.Contains(
            $">>> V-1 service back: the production image {ProductionImage} carries no commit marker naming V-1's commit (its org.opencontainers.image.revision label names commit {OtherCommit}, which neither proves nor refuses V-1); it is the image APPLICATION_QA_V1_ATTESTED_IMAGES attests for V-1's {V1Commit} (an attestation, not a proof by a marker).",
            run.Errors, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAttestedImageWithoutAnyMarker_IsSaidToCarryNone()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["APPLICATION_QA_V1_ATTESTED_IMAGES"] = $"commit={V1Commit},back={ProductionImage}";

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains(
            $">>> V-1 service back: the production image {ProductionImage} carries no commit marker; it is the image APPLICATION_QA_V1_ATTESTED_IMAGES attests for V-1's {V1Commit} (an attestation, not a proof by a marker).",
            run.Errors, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("commit=" + V1Commit + ",back=sha256:fedcba9876543210", "not sha256:fedcba9876543210, the image APPLICATION_QA_V1_ATTESTED_IMAGES attests")]
    [InlineData("commit=" + OtherCommit + ",back=" + ProductionImage, "APPLICATION_QA_V1_ATTESTED_IMAGES attests commit " + OtherCommit + ", not V-1's")]
    public async Task AnAttestationOfAnotherImageOrCommit_IsRefused(string attestation, string reason)
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["APPLICATION_QA_V1_ATTESTED_IMAGES"] = attestation;

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains(reason, run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("tag ", StringComparison.Ordinal));
        Assert.Contains(workspace.DockerCalls, call => call.Contains(" up -d --build ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARevisionLabelOfAnotherCommit_InheritedFromABaseImage_LeavesTheAttestationValid()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["FAKE_PROD_IMAGE_REVISION"] = OtherCommit;
        environment["APPLICATION_QA_V1_ATTESTED_IMAGES"] = $"commit={V1Commit},back={ProductionImage}";

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains($"tag {ProductionImage} {Stack}-back", workspace.DockerCalls);
        Assert.Contains("an attestation, not a proof by a marker", run.Errors, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAttestation_NeverOverridesAMarkerThatNamesAnotherCommit()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: OtherCommit);
        var environment = StepEnvironment();
        environment["APPLICATION_QA_V1_ATTESTED_IMAGES"] = $"commit={V1Commit},back={ProductionImage}";

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains($"runs commit {OtherCommit}", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("tag ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProductionRunsAnotherCommit_V1IsBuiltFromItsSource_AndTheStepSaysWhy()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: OtherCommit);

        var run = await workspace.RunAsync(StepShell(DeployV1), StepEnvironment());

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains("WARNING: V-1 is built from its sealed source, not started from images: the images production runs:", run.Errors, StringComparison.Ordinal);
        Assert.Contains($"runs commit {OtherCommit}", run.Errors, StringComparison.Ordinal);
        Assert.Contains($"not V-1's {V1Commit}", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("tag ", StringComparison.Ordinal));
        Assert.Contains(workspace.DockerCalls, call => call.Contains(" up -d --build ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoProductionContainerOnThisHost_V1IsBuiltFromItsSource_AndTheStepSaysWhy()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: V1Commit);
        var environment = StepEnvironment();
        environment.Remove("FAKE_PROD_CONTAINER");

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains(
            $"no running container of the service back in the production Compose project {ProductionProject} on this host",
            run.Errors,
            StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("tag ", StringComparison.Ordinal));
        Assert.Contains(workspace.DockerCalls, call => call.Contains(" up -d --build ", StringComparison.Ordinal));
    }

    /// <summary>A project with no earlier release recorded as deployed gets no retained V-1 payload (QA_MODE Bootstrap): V-1 is
    /// neither built nor started, the run goes on, and the skipped rollback is said on the error stream, never shown as done.</summary>
    [Theory]
    [InlineData(DeployV1)]
    [InlineData(RollBackToV1)]
    public async Task NeverReleased_V1IsNotDeployed_AndTheSkippedRollbackIsAttestedOnTheErrorStream(string step)
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: null);
        var environment = StepEnvironment();
        environment["QA_MODE"] = "Bootstrap";

        var run = await workspace.RunAsync(StepShell(step), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Empty(workspace.DockerCalls);
        Assert.Contains("WARNING: Bootstrap attestation:", run.Errors, StringComparison.Ordinal);
        Assert.Contains("the rollback is skipped, not exercised", run.Errors, StringComparison.Ordinal);
    }

    /// <summary>lexaidos-qa run 4814: V-1 exists, no production container on this host proves it, and its sealed source no
    /// longer restores because of an advisory published since. The step fails, names the advisory and says what to do; the
    /// restore is never retried with NuGet audit relaxed.</summary>
    [Theory]
    [InlineData(DeployV1, "V-1 did not start in the disposable stack.")]
    [InlineData(RollBackToV1, "V-1 does not start on the database of V: rolling back would fail.")]
    public async Task ReleasedWithoutProductionImages_AndARestoreStoppedByAnAdvisory_FailsNamingTheAdvisory(string step, string lastLine)
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: V1Commit);
        var environment = StepEnvironment();
        environment.Remove("FAKE_PROD_CONTAINER");
        environment["FAKE_COMPOSE_UP_ERR"] =
            "#14 4.512 /src/src/Lexaidos.Back/Lexaidos.Back.csproj : error NU1903: Warning As Error: Package 'Microsoft.Bcl.Cryptography' 10.0.2 has a known high severity vulnerability, https://github.com/advisories/GHSA-jhxf-6qff-p2jg [/src/Lexaidos.slnx]\n"
            + "#14 4.513 /src/src/Lexaidos.Api/Lexaidos.Api.csproj : error NU1903: Warning As Error: Package 'Microsoft.Bcl.Cryptography' 10.0.2 has a known high severity vulnerability, https://github.com/advisories/GHSA-jhxf-6qff-p2jg [/src/Lexaidos.slnx]\n"
            + "failed to solve: process \"/bin/sh -c dotnet restore\" did not complete successfully: exit code: 1";

        var run = await workspace.RunAsync(StepShell(step), environment);

        Assert.Equal(1, run.ExitCode);
        var errors = run.Errors.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(lastLine, errors[^1]);
        Assert.Single(errors, line => line ==
            "ERROR V-1 restore: NU1903: Package 'Microsoft.Bcl.Cryptography' 10.0.2 has a known high severity vulnerability, https://github.com/advisories/GHSA-jhxf-6qff-p2jg");
        var explanation = Assert.Single(errors, line => line.StartsWith($"ERROR V-1 (commit {V1Commit}) cannot be rebuilt from its sealed source", StringComparison.Ordinal));
        Assert.Contains($"no running container of the service back in the production Compose project {ProductionProject} on this host", explanation, StringComparison.Ordinal);
        // O-41: redeploying V-1 rebuilds the same sealed source, which stops on the same advisory: the advice no longer
        // loops on it, it names what really makes V-1 startable.
        Assert.DoesNotContain("redeploy V-1", explanation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Redeploying V-1's release does not help", explanation, StringComparison.Ordinal);
        Assert.Contains("this QA runs on the server where production runs V-1", explanation, StringComparison.Ordinal);
        Assert.Contains("APPLICATION_QA_ENABLED=false", explanation, StringComparison.Ordinal);
        Assert.Contains("A fast release does not replace V-1", explanation, StringComparison.Ordinal);
        Assert.Contains("the images published with V-1's release: no image was published with V-1's release", explanation, StringComparison.Ordinal);
        var up = Assert.Single(workspace.DockerCalls, call => call.Contains(" up -d ", StringComparison.Ordinal));
        Assert.Contains(" up -d --build ", up, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.Contains("NuGetAudit", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ABuildThatFailsWithoutAnAdvisory_NamesNoAdvisory()
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: V1Commit);
        var environment = StepEnvironment();
        environment.Remove("FAKE_PROD_CONTAINER");
        environment["FAKE_COMPOSE_UP_ERR"] = "error CS1002: ; expected";

        var run = await workspace.RunAsync(StepShell(DeployV1), environment);

        Assert.Equal(1, run.ExitCode);
        Assert.DoesNotContain("ERROR V-1 restore:", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("cannot be rebuilt", run.Errors, StringComparison.Ordinal);
        Assert.Contains("error CS1002: ; expected", run.Output + run.Errors, StringComparison.Ordinal);
    }

    /// <summary>The teardown's <c>down --rmi local</c> cannot remove the last tag of an image a container uses (Docker keeps it
    /// and Compose exits 0), and the QA never forces it: an image production runs only by its id is not reused.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(Stack + "-back:latest")]
    public async Task AProductionImageWithoutATagOfItsOwn_IsNotReused_AndTheStepSaysWhy(string productionTags)
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: V1Commit);
        var environment = StepEnvironment();
        environment["FAKE_PROD_IMAGE_TAGS"] = productionTags;

        var run = await workspace.RunAsync(StepShell(RollBackToV1), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains($"the image production runs for back ({ProductionImage}) carries no tag of its own", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("tag ", StringComparison.Ordinal));
        Assert.Contains(workspace.DockerCalls, call => call.Contains(" up -d --build ", StringComparison.Ordinal));
    }

    /// <summary>After V-1 started from the production image, the teardown removes the stack through <c>down --rmi local</c>
    /// only (which untags the stack's tag and leaves the production tag), never removes or forces an image itself, and
    /// succeeds; a tag Docker kept is said on the error stream.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(Stack + "-back:latest")]
    public async Task TheTeardownAfterTheReusePath_RemovesOnlyThroughDown_NeverForcesAnImage_AndSaysALeftTag(string leftTags)
    {
        using var workspace = QaWorkspace.Create(releaseInfoCommit: V1Commit);
        var environment = StepEnvironment();
        var deploy = await workspace.RunAsync(StepShell(DeployV1), environment);
        Assert.True(deploy.ExitCode == 0, deploy.Errors);
        Assert.Contains($"tag {ProductionImage} {Stack}-back", workspace.DockerCalls);
        environment["QA_STACK_DEPLOYED"] = "true";
        environment["FAKE_LEFT_TAGS"] = leftTags;
        var deployCalls = workspace.DockerCalls.Count;

        var run = await workspace.RunAsync(StepShell(Teardown), environment);

        Assert.True(run.ExitCode == 0, run.Errors);
        var teardownCalls = workspace.DockerCalls.Skip(deployCalls).ToList();
        Assert.Contains($"compose -p {Stack} --env-file ../.qa-env -f {ComposeFile} down -v --remove-orphans --rmi local", teardownCalls);
        Assert.DoesNotContain(teardownCalls, call =>
            call.StartsWith("rmi", StringComparison.Ordinal)
            || call.StartsWith("image rm", StringComparison.Ordinal)
            || call.StartsWith("tag ", StringComparison.Ordinal)
            || call.Contains(ProductionImage, StringComparison.Ordinal));
        Assert.Contains($"Disposable stack {Stack} destroyed.", run.Output, StringComparison.Ordinal);
        if (leftTags.Length == 0)
            Assert.DoesNotContain("left these image tags", run.Errors, StringComparison.Ordinal);
        else
            Assert.Contains($"docker compose down left these image tags of {Stack} (an image still in use keeps its last tag, never forced off): {leftTags}", run.Errors, StringComparison.Ordinal);
    }

    /// <summary>The output variables a step published, read from its log the way the agent reads them (the platform's
    /// setvariable marker, one per line).</summary>
    private static Dictionary<string, string> Outputs(string output)
    {
        const string Marker = "##aetheus[setvariable name=";
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.ReplaceLineEndings("\n").Split('\n'))
        {
            if (!line.StartsWith(Marker, StringComparison.Ordinal)) continue;
            var close = line.IndexOf(']', StringComparison.Ordinal);
            outputs[line[Marker.Length..close]] = line[(close + 1)..];
        }
        return outputs;
    }

    private static string StepShell(string name) => YamlParsingHelper.FlattenJobs(Template)
        .SelectMany(stage => stage.Steps).Single(step => step.Name == name).Shell!;

    private static Dictionary<string, string> StepEnvironment() => new(StringComparer.Ordinal)
    {
        ["APPLICATION_QA_ENV_ISOLATION"] = Template.Variables["APPLICATION_QA_ENV_ISOLATION"],
        ["APPLICATION_QA_MAIL_CATCHER"] = Template.Variables["APPLICATION_QA_MAIL_CATCHER"],
        ["APPLICATION_QA_V1_IMAGES"] = Template.Variables["APPLICATION_QA_V1_IMAGES"],
        ["APPLICATION_QA_V1_SDK"] = Template.Variables["APPLICATION_QA_V1_SDK"],
        ["APPLICATION_QA_BUILDX_SETUP"] = Template.Variables["APPLICATION_QA_BUILDX_SETUP"],
        ["QA_STACK"] = Stack,
        ["QA_MODE"] = "NMinusOne",
        ["COMPOSE_FILE"] = ComposeFile,
        ["FAKE_PROD_PROJECT"] = ProductionProject,
        ["FAKE_PROD_CONTAINER"] = "c0ffee",
        ["FAKE_PROD_IMAGE"] = ProductionImage
    };

    /// <summary>A scratch workspace: V-1's unpacked source, the retained payload's commit, the stack's environment and ports,
    /// the release directory of the production container, and a <c>docker</c> that answers like a host where the production
    /// Compose project runs one built service (back) beside a pulled one (db), plus a <c>curl</c> that answers 200.</summary>
    private sealed class QaWorkspace : IDisposable
    {
        private const string FakeDocker = """
            #!/bin/sh
            printf '%s\n' "$*" >> "$FAKE_DOCKER_LOG"
            case "$1" in
              compose)
                case " $* " in
                  *" up "*) if test -n "${FAKE_COMPOSE_UP_ERR:-}"; then printf '%s\n' "$FAKE_COMPOSE_UP_ERR" >&2; exit 1; fi ;;
                  *" config --images "*)
                    printf '%s-back\npostgres:18-alpine\n' "$QA_STACK"
                    test -z "${FAKE_WORKER_CONTAINER:-}" || printf '%s-worker\n' "$QA_STACK" ;;
                  *" config "*) cat "$FAKE_COMPOSE_CONFIG" ;;
                esac ;;
              ps)
                case " $* " in
                  *"label=com.docker.compose.project=$FAKE_PROD_PROJECT "*"label=com.docker.compose.service=back "*)
                    test -z "${FAKE_PROD_CONTAINER:-}" || echo "$FAKE_PROD_CONTAINER" ;;
                  *"label=com.docker.compose.project=$FAKE_PROD_PROJECT "*"label=com.docker.compose.service=worker "*)
                    test -z "${FAKE_WORKER_CONTAINER:-}" || echo "$FAKE_WORKER_CONTAINER" ;;
                esac ;;
              inspect)
                worker=0; test "$4" != "${FAKE_WORKER_CONTAINER:-}" || worker=1
                case "$3" in
                  *working_dir*) echo "$FAKE_PROD_WORKDIR" ;;
                  *Config.Env*)
                    if test "$worker" = 1; then commit="${FAKE_WORKER_ENV_COMMIT:-}"; else commit="${FAKE_PROD_ENV_COMMIT:-}"; fi
                    printf 'PATH=/usr/bin\nSOURCE_COMMIT=%s\n' "$commit" ;;
                  *.Image*) if test "$worker" = 1; then echo "$FAKE_WORKER_IMAGE"; else echo "$FAKE_PROD_IMAGE"; fi ;;
                esac ;;
              image)
                case " $* " in
                  *" inspect "*RepoTags*) printf '%s\n' "${FAKE_PROD_IMAGE_TAGS-atlas-prod-back:latest}" ;;
                  *" inspect "*image.revision*) printf '%s\n' "${FAKE_PROD_IMAGE_REVISION:-<no value>}" ;;
                  *" ls "*) test -z "${FAKE_LEFT_TAGS:-}" || printf '%s\n' "$FAKE_LEFT_TAGS" ;;
                  *) exit 1 ;;
                esac ;;
              network) if test "$2" = ls; then echo net1; fi ;;
            esac
            exit 0
            """;

        /// <summary>A release directory whose Compose file sits in <paramref name="subfolder"/>, and the <c>.release-info</c>
        /// of <paramref name="commit"/> in <paramref name="releaseInfoIn"/>. Returns the directory Compose labels its containers with.</summary>
        public string InRelease(string subfolder, string releaseInfoIn, string commit)
        {
            var composeDirectory = Directory.CreateDirectory(Path.Combine(Root, "releases", "20261221-a1b2c3", subfolder)).FullName;
            Write(Path.Combine(releaseInfoIn, ".release-info"), $"APP_VERSION=1.4.0\nSOURCE_COMMIT={commit}\n");
            return composeDirectory.Replace('\\', '/');
        }

        private const string FakeCurl = """
            #!/bin/sh
            printf '200'
            """;

        private QaWorkspace() => Root = Directory.CreateTempSubdirectory("qa-v1-images-").FullName;

        private string Root { get; }

        private string Bin => Path.Combine(Root, "fakebin");

        public IReadOnlyList<string> DockerCalls =>
            File.Exists(Path.Combine(Root, "docker.log"))
                ? [.. File.ReadAllText(Path.Combine(Root, "docker.log")).ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)]
                : [];

        public static QaWorkspace Create(string? releaseInfoCommit, bool withWorker = false)
        {
            var workspace = new QaWorkspace();
            workspace.Write(Path.Combine(".qa-v1", ComposeFile), "services: {}\n");
            workspace.Write(Path.Combine(".qa-v", ComposeFile), "services: {}\n");
            workspace.Write(".qa-env", "ENV='qa'\n");
            workspace.Write(".qa-ports", "24242\n");
            workspace.Write(Path.Combine(".nminus1", ".pipeline-artifacts", "source-commit"), V1Commit + "\n");
            Directory.CreateDirectory(Path.Combine(workspace.Root, "prod-release"));
            if (releaseInfoCommit is not null)
                workspace.Write(Path.Combine("prod-release", ".release-info"), $"APP_VERSION=1.4.0\nSOURCE_COMMIT={releaseInfoCommit}\n");
            workspace.Write("compose-config.yml", $"""
                name: {Stack}
                services:
                  back:
                    build:
                      context: /src/.qa-v1
                      dockerfile: Dockerfile
                    networks:
                      default: null
                  db:
                    image: postgres:18.7-alpine
                    networks:
                      default: null
                {(withWorker ? "  worker:\n    build:\n      context: /src/.qa-v1\n" : "")}networks:
                  default:
                    name: {Stack}_default
                """);
            if (withWorker)
                workspace.Write("with-worker", "1\n");
            workspace.Write(Path.Combine("fakebin", "docker"), FakeDocker);
            workspace.Write(Path.Combine("fakebin", "curl"), FakeCurl);
            if (!OperatingSystem.IsWindows())
            {
                foreach (var tool in new[] { "docker", "curl" })
                    File.SetUnixFileMode(Path.Combine(workspace.Bin, tool), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            return workspace;
        }

        public async Task<(int ExitCode, string Output, string Errors)> RunAsync(string script, Dictionary<string, string> environment)
        {
            var ct = TestContext.Current.CancellationToken;
            var shell = ExecutableLocator.Require("sh", OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\sh.exe" : "/bin/sh");
            var startInfo = new ProcessStartInfo(shell)
            {
                WorkingDirectory = Root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            // The step text goes through a file: a Windows command line cannot carry its quotes and line breaks faithfully.
            Write(".step.sh", $"PATH=\"{ToShellPath(Bin)}:$PATH\"; export PATH\n{script}\n");
            startInfo.ArgumentList.Add("-eu");
            startInfo.ArgumentList.Add(".step.sh");
            foreach (var (name, value) in environment)
                startInfo.Environment[name] = value;
            startInfo.Environment["FAKE_DOCKER_LOG"] = ToShellPath(Path.Combine(Root, "docker.log"));
            startInfo.Environment["FAKE_COMPOSE_CONFIG"] = ToShellPath(Path.Combine(Root, "compose-config.yml"));
            startInfo.Environment["FAKE_PROD_WORKDIR"] = ToShellPath(environment.GetValueOrDefault("FAKE_PROD_WORKDIR", Path.Combine(Root, "prod-release")));
            if (File.Exists(Path.Combine(Root, "with-worker")))
            {
                // A second built service (worker), run by its own production container on its own image.
                startInfo.Environment["FAKE_WORKER_CONTAINER"] = "w0rker";
                startInfo.Environment["FAKE_WORKER_IMAGE"] = WorkerImage;
            }
            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await output, await errors);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);

        private void Write(string relative, string content)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content.ReplaceLineEndings("\n"), new UTF8Encoding(false));
        }

        private static string ToShellPath(string path) =>
            OperatingSystem.IsWindows()
                ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
                : path;
    }
}
