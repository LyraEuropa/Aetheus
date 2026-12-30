// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// PLAN-003: the stage-side model of runner demands. <c>os: any</c> and no <c>os</c> mean the same (no requirement,
/// no warning), an existing <c>os: linux</c> keeps meaning Linux, <c>shell.powershell</c> pins Windows while <c>shell.posix</c>
/// pins no system (L51: a Windows agent with Git's bash meets it), an unknown or
/// contradictory demand is a definition error, and the run's workspace is placed where every stage that follows it can
/// run, so an OS-less first stage never strands a later Linux stage on another machine.
/// </summary>
public sealed class RunnerDemandsModelTests
{
    [Theory]
    [InlineData(null, new string[0], null)]
    [InlineData("any", new string[0], null)]
    [InlineData("ANY", new[] { "docker" }, null)]
    [InlineData("linux", new string[0], "linux")]
    [InlineData("linux", new[] { "docker" }, "linux")]
    [InlineData(null, new[] { "shell.posix" }, null)]
    [InlineData("linux", new[] { "shell.posix" }, "linux")]
    [InlineData("any", new[] { "shell.powershell" }, "windows")]
    [InlineData("windows", new[] { "shell.posix" }, "windows")]
    public void EffectiveOs_KeepsAnExplicitOs_ElseThePinnedFamily_ElseNone(string? os, string[] demands, string? expected) =>
        Assert.Equal(expected, RunnerDemands.EffectiveOs(os, demands));

    [Fact]
    public void OsAny_IsRecognized_AndMeansNoRequirement()
    {
        Assert.False(OsTypeHelper.IsUnrecognized("any"));
        Assert.Equal(OsType.Unknown, OsTypeHelper.Parse("any"));
        Assert.True(OsTypeHelper.IsUnrecognized("solaris"));
    }

    [Fact]
    public void TheValidator_AcceptsKnownDemands_AndOsAny_WithoutWarning()
    {
        var (errors, warnings) = Validate("""
            name: p
            stages:
              - name: Build
                os: any
                demands: [shell.posix, docker]
                steps:
                  - name: build
                    shell: echo ok
            """);

        Assert.Empty(errors);
        Assert.DoesNotContain(warnings, warning => warning.Contains("unrecognized os", StringComparison.Ordinal));
    }

    [Fact]
    public void TheValidator_RefusesAnUnknownDemand_TwoFamilies_AndAContradictionWithOs()
    {
        var (errors, _) = Validate("""
            name: p
            stages:
              - name: Unknown
                demands: [gpu]
                steps:
                  - name: a
                    shell: echo a
              - name: Both
                demands: [shell.posix, shell.powershell]
                steps:
                  - name: b
                    shell: echo b
              - name: Contradiction
                os: linux
                jobs:
                  - name: Job
                    demands: [shell.powershell]
                    steps:
                      - name: c
                        shell: echo c
              - name: WindowsBash
                os: windows
                demands: [shell.posix]
                steps:
                  - name: d
                    shell: echo d
            """);

        Assert.Contains(errors, error => error.Contains("Stage 'Unknown': unknown demand 'gpu'", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Stage 'Both': demands 'shell.posix' and 'shell.powershell'", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Job 'Job' in stage 'Contradiction': os 'linux' contradicts", StringComparison.Ordinal));
        // L51: a Windows agent that reports Git's bash meets shell.posix, so os: windows beside it is a valid request.
        Assert.DoesNotContain(errors, error => error.Contains("WindowsBash", StringComparison.Ordinal));
    }

    // Review L46: each leg of an os matrix axis is placed on its own OS (PipelineMatrixLegServerResolver), which a
    // PowerShell demand would contradict on the Linux leg. L51: shell.posix pins no system, so it may sit beside the axis
    // (the Windows leg then needs an agent with Git's bash).
    [Fact]
    public void TheValidator_RefusesAPowerShellDemandBesideAnOsMatrixAxis_OnTheStageAndOnItsJobs()
    {
        var (errors, _) = Validate("""
            name: p
            stages:
              - name: Cross
                demands: [shell.posix]
                matrix:
                  os: [linux, windows]
                steps:
                  - name: a
                    shell: echo a
              - name: Jobs
                matrix:
                  os: [linux, windows]
                jobs:
                  - name: Job
                    demands: [shell.powershell]
                    steps:
                      - name: b
                        shell: echo b
              - name: DockerOnly
                demands: [docker]
                matrix:
                  os: [linux, windows]
                steps:
                  - name: c
                    shell: echo c
            """);

        Assert.DoesNotContain(errors, error => error.Contains("Cross", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Job 'Job' in stage 'Jobs': a shell demand pins the windows system", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, error => error.Contains("DockerOnly", StringComparison.Ordinal) && error.Contains("matrix", StringComparison.Ordinal));
    }

    [Fact]
    public void AJob_InheritsTheStageDemands_UnlessItDeclaresItsOwn()
    {
        var definition = Parse("""
            name: p
            stages:
              - name: Build
                demands: [shell.posix]
                jobs:
                  - name: Inherits
                    steps:
                      - name: a
                        shell: echo a
                  - name: Own
                    demands: [docker]
                    steps:
                      - name: b
                        shell: echo b
            """);

        var flattened = YamlParsingHelper.FlattenJobs(definition);

        Assert.Equal([RunnerDemands.PosixShell], flattened.Single(stage => stage.Name == "Inherits").Demands);
        Assert.Equal([RunnerDemands.Docker], flattened.Single(stage => stage.Name == "Own").Demands);
    }

    [Fact]
    public void TheWorkspace_OfAnOsLessFirstStage_FollowedByALinuxStage_IsPlacedOnLinux()
    {
        var workspace = PipelineWorkspaceRunnerStage.For(Parse("""
            name: p
            stages:
              - name: Checkout
                steps:
                  - name: checkout
                    checkout: true
              - name: Compile
                os: linux
                depends_on: [Checkout]
                steps:
                  - name: compile
                    shell: dotnet build
              - name: Deploy
                environment: prod
                os: windows
                depends_on: [Compile]
                steps:
                  - name: deploy
                    shell: echo deploy
            """), NoVariable);

        Assert.Equal("Checkout", workspace?.Name);
        Assert.Equal("linux", workspace?.Os);
    }

    [Fact]
    public void TheWorkspace_OfStagesThatAllAskNoOs_StaysUnconstrained_AndAddsDockerWhenAStageNeedsIt()
    {
        var definition = Parse("""
            name: p
            stages:
              - name: Checkout
                steps:
                  - name: checkout
                    checkout: true
              - name: Scan
                depends_on: [Checkout]
                steps:
                  - name: secrets
                    type: scanner
                    scanner: gitleaks
            """);

        var workspace = PipelineWorkspaceRunnerStage.For(definition, NoVariable);

        Assert.Null(workspace?.Os);
        Assert.Contains(RunnerDemands.Docker, workspace!.Demands);
    }

    private static readonly Dictionary<string, string> NoVariable = [];

    private const string ConditionalNeeds = """
        name: p
        parameters:
          - name: stackKind
            type: string
            default: none
        stages:
          - name: Checkout
            steps:
              - name: checkout
                checkout: true
              - name: find
                shell: |
                  echo "##aetheus[setvariable name=FOUND]yes"
          - name: Stack
            demands: [docker, shell.posix]
            condition: "CONDITION"
            depends_on: [Checkout]
            steps:
              - name: up
                shell: docker compose up -d
        """;

    // A condition decided on the run's variables: the stage that never runs asks nothing of the workspace's runner.
    [Theory]
    [InlineData("ne(variables['COMPOSE_FILE'], '')", "COMPOSE_FILE", "", false)]
    [InlineData("ne(variables['COMPOSE_FILE'], '')", "COMPOSE_FILE", "compose.yml", true)]
    [InlineData("eq(variables['stackKind'], 'compose')", "stackKind", "none", false)]
    [InlineData("eq(variables['stackKind'], 'compose')", "stackKind", "compose", true)]
    public void AStageWhoseConditionIsDecided_AsksDockerAndTheShell_OnlyWhenItRuns(
        string condition, string name, string value, bool demanded) =>
        AssertStackNeeds(condition, new() { [name] = value }, demanded);

    // Not decided yet: absent, still a reference, published by a step (FOUND), set by the control plane, or a status.
    [Theory]
    [InlineData("eq(variables['COMPOSE_FILE'], 'x')", "OTHER", "y")]
    [InlineData("eq(variables['COMPOSE_FILE'], 'x')", "COMPOSE_FILE", "$(LATER)")]
    [InlineData("eq(variables['FOUND'], 'yes')", "FOUND", "no")]
    [InlineData("eq(variables['BUILD_SOURCEVERSION'], 'x')", "BUILD_SOURCEVERSION", "y")]
    [InlineData("failed()", "OTHER", "y")]
    public void AStageWhoseConditionCannotBeDecidedYet_KeepsItsNeeds(string condition, string name, string value) =>
        AssertStackNeeds(condition, new() { [name] = value }, demanded: true);

    private static void AssertStackNeeds(string condition, Dictionary<string, string> variables, bool demanded)
    {
        var workspace = PipelineWorkspaceRunnerStage.For(
            Parse(ConditionalNeeds.Replace("CONDITION", condition, StringComparison.Ordinal)), variables);

        Assert.Equal(demanded, workspace!.Demands.Contains(RunnerDemands.Docker));
        Assert.Equal(demanded, workspace.Demands.Contains(RunnerDemands.PosixShell));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("compose.yml", true)]
    public void AFirstStageThatNeverRuns_LeavesItsDockerDemandOut_AndTheSystemUnchanged(string composeFile, bool demanded)
    {
        var definition = Parse("""
            name: p
            stages:
              - name: Stack
                os: linux
                demands: [docker]
                condition: "ne(variables['COMPOSE_FILE'], '')"
                steps:
                  - name: up
                    shell: docker compose up -d
              - name: Tests
                depends_on: [Stack]
                steps:
                  - name: test
                    shell: make test
            """);

        var workspace = PipelineWorkspaceRunnerStage.For(definition, new Dictionary<string, string> { ["COMPOSE_FILE"] = composeFile })!;

        Assert.Equal(demanded, workspace.Demands.Contains(RunnerDemands.Docker));
        Assert.Equal("linux", workspace.Os);
        Assert.Equal("linux", PipelineWorkspaceRunnerStage.WorkspaceOs(YamlParsingHelper.FlattenJobs(definition)));
    }

    [Fact]
    public void APipelineThatMixesSystemsOnPurpose_KeepsItsFirstStageUnchanged()
    {
        var definition = Parse("""
            name: p
            stages:
              - name: Linux build
                os: linux
                steps:
                  - name: a
                    shell: echo a
              - name: Windows build
                os: windows
                steps:
                  - name: b
                    shell: echo b
            """);

        var stages = YamlParsingHelper.FlattenJobs(definition);
        var first = stages[0];

        Assert.Equal(first, PipelineWorkspaceRunnerStage.For(definition, NoVariable));
        Assert.Null(PipelineWorkspaceRunnerStage.WorkspaceOs(stages));
        var follower = first with { Name = "Report", Os = null };
        Assert.Same(follower, PipelineWorkspaceRunnerStage.Placed([.. stages, follower], follower));
    }

    // L51: a later stage that runs POSIX scripts on the workspace runner makes the clone go to a runner with a bash,
    // whatever its system: a Windows agent without Git's bash would strand that stage away from the checkout.
    [Fact]
    public void TheWorkspace_OfAnOsLessPipelineWithAPosixStage_DemandsThePosixShell_AndNoSystem()
    {
        var workspace = PipelineWorkspaceRunnerStage.For(Parse("""
            name: p
            stages:
              - name: Checkout
                steps:
                  - name: checkout
                    checkout: true
              - name: Clean
                demands: [shell.posix]
                depends_on: [Checkout]
                steps:
                  - name: clean
                    shell: rm -rf .analysis
              - name: Contained
                demands: [docker]
                depends_on: [Clean]
                steps:
                  - name: scan
                    type: scanner
                    scanner: gitleaks
            """), NoVariable);

        Assert.Null(workspace?.Os);
        Assert.Contains(RunnerDemands.PosixShell, workspace!.Demands);
        Assert.Contains(RunnerDemands.Docker, workspace.Demands);
    }

    [Theory]
    [InlineData(OsType.Linux, null, true)]
    [InlineData(OsType.Linux, "[\"pipeline.build\"]", true)]
    [InlineData(OsType.Windows, "[\"pipeline.build\"]", false)]
    [InlineData(OsType.Windows, "[\"pipeline.build\",\"shell.posix\"]", true)]
    [InlineData(OsType.Unknown, null, false)]
    public void APosixShell_IsMetByLinux_AndByAnAgentThatReportsGitsBash(OsType os, string? capabilities, bool expected) =>
        Assert.Equal(expected, RunnerDemands.SatisfiesPosixShell(os, capabilities));

    private static PipelineYamlDefinition Parse(string yaml) =>
        YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(yaml);

    private static (List<string> Errors, List<string> Warnings) Validate(string yaml)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        PipelineDefinitionValidator.ValidateStages(Parse(yaml), errors, warnings);
        return (errors, warnings);
    }
}
