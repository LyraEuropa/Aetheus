// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Recette R-14: release-fast starts and restores its colour by scripts, so its run finished Failed
/// where a typed deploy-prod finished RolledBack. A stage declares <c>deployment_role</c> and is judged
/// like the typed step it stands for.
/// </summary>
public sealed class PipelineDeploymentStagesTests
{
    private const string ScriptedYaml = """
        name: release-fast
        trigger: manual
        stages:
          - name: Deploy blue-green
            deployment_role: start
            steps:
              - name: Deploy production blue-green
                shell: sh deploy.sh
          - name: Notify
            condition: "failed()"
            steps:
              - name: mail
                shell: echo failed
          - name: Roll back on failure or missing confirmation
            condition: "failed()"
            deployment_role: rollback
            steps:
              - name: Restore previous colour
                shell: sh rollback.sh
        """;

    private static PipelineYamlDefinition Parse(string yaml) => YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(yaml);

    private static PipelineStageDefinition Stage(string? role, string? condition = null, string? stepType = null, string? executionRole = null) => new()
    {
        ExecutionRole = executionRole,
        Name = "s",
        DeploymentRole = role,
        Condition = condition,
        Steps = [new PipelineStepDefinition { Name = "x", Type = stepType ?? string.Empty, Shell = stepType is null ? "true" : string.Empty }]
    };

    [Fact]
    public void R_14_TheYamlKey_IsReadAsTheStagesDeploymentRole()
    {
        var definition = Parse(ScriptedYaml);

        Assert.Equal(PipelineDeploymentRoles.Start, definition.Stages[0].DeploymentRole);
        Assert.Null(definition.Stages[1].DeploymentRole);
        Assert.Equal(PipelineDeploymentRoles.Rollback, definition.Stages[2].DeploymentRole);
    }

    [Fact]
    public void R_14_ScriptStagesThatDeclareTheirRole_AreTheStartAndRollbackStages()
    {
        var definition = Parse(ScriptedYaml);

        Assert.Equal(["Deploy blue-green"], PipelineDeploymentStages.StartNames(definition));
        // The failure handler that only mails never makes a failed run a rolled-back one.
        Assert.Equal(["Roll back on failure or missing confirmation"], PipelineDeploymentStages.RollbackNames(definition));
    }

    [Fact]
    public void R_14_TheJobsOfAStage_InheritItsRole()
    {
        var definition = new PipelineYamlDefinition
        {
            Name = "jobs",
            Stages =
            [
                new PipelineStageDefinition
                {
                    Name = "Deploy",
                    DeploymentRole = PipelineDeploymentRoles.Start,
                    Jobs = [new PipelineJobDefinition { Name = "deploy-job", Steps = [new PipelineStepDefinition { Name = "x", Shell = "true" }] }]
                }
            ]
        };

        Assert.Equal(["deploy-job"], PipelineDeploymentStages.StartNames(definition));
    }

    [Theory]
    [InlineData(PipelineDeploymentRoles.Rollback, "failed()", null, true)]
    [InlineData("ROLLBACK", " failed() ", null, true)]
    [InlineData(null, "failed()", "bluegreen-rollback", true)]
    [InlineData(PipelineDeploymentRoles.Rollback, null, null, false)]
    [InlineData(PipelineDeploymentRoles.Rollback, "always()", null, false)]
    [InlineData(null, "failed()", null, false)]
    [InlineData(PipelineDeploymentRoles.Start, "failed()", null, false)]
    public void R_14_ARollbackStage_IsAFailureHandlerThatUndoesTheDeployment(string? role, string? condition, string? stepType, bool expected)
    {
        var stage = Stage(role, condition, stepType);

        Assert.Equal(expected, PipelineDeploymentStages.IsRollback(stage));
        // The cancellation keeps the same stages running.
        Assert.Equal(expected, PipelineRunControlService.IsDeploymentRollback(stage));
    }

    [Theory]
    [InlineData(PipelineDeploymentRoles.Start, null, true)]
    [InlineData(null, "bluegreen-up", true)]
    [InlineData(null, null, false)]
    [InlineData(PipelineDeploymentRoles.Rollback, null, false)]
    public void R_14_AStartStage_StartsTheDeployment(string? role, string? stepType, bool expected) =>
        Assert.Equal(expected, PipelineDeploymentStages.IsStart(Stage(role, stepType: stepType)));

    [Theory]
    [InlineData("start", null, null)]
    [InlineData("rollback", "failed()", null)]
    [InlineData("deploy", null, "deployment_role must be one of start, rollback.")]
    [InlineData("rollback", null, "deployment_role: rollback requires condition: failed().")]
    [InlineData("rollback", "always()", "deployment_role: rollback requires condition: failed().")]
    public void R_14_TheValidator_RefusesAnUnknownRoleAndARollbackThatIsNotAFailureHandler(string role, string? condition, string? error)
    {
        var definition = new PipelineYamlDefinition
        {
            Name = "p",
            Stages = [new PipelineStageDefinition { Name = "s", Agent = "linux-01", DeploymentRole = role, Condition = condition, Steps = [new PipelineStepDefinition { Name = "x", Shell = "true" }] }]
        };
        var errors = new List<string>();

        PipelineDefinitionValidator.ValidateStages(definition, errors, []);

        var roleErrors = errors.Where(message => message.Contains("deployment_role", StringComparison.Ordinal)).ToList();
        if (error is null) Assert.Empty(roleErrors);
        else Assert.Equal($"Stage 's': {error}", Assert.Single(roleErrors));
    }

    [Theory]
    [InlineData("deploy", null, null, true)]
    [InlineData(null, "bluegreen-commit", null, true)]
    [InlineData(null, "deploy", null, true)]
    [InlineData(null, null, "rollback", true)]
    [InlineData("build", null, null, false)]
    [InlineData(null, "smoke", null, false)]
    public void D21_27_AStageDeploys_ByItsExecutionRoleItsStepsOrItsDeploymentRole(
        string? executionRole, string? stepType, string? deploymentRole, bool deploys)
    {
        var stage = Stage(deploymentRole, stepType: stepType, executionRole: executionRole);

        Assert.Equal(deploys, PipelineDeploymentStages.Deploys(stage));
    }

    // The shape of a blue-green production deployment and of its reversal: every stage is never held, and their workspace
    // preparation neither.
    [Theory]
    [InlineData(DeployYaml)]
    [InlineData(RevertYaml)]
    public void D21_27_AProductionPipeline_DeploysFromItsFirstStageToItsLast(string yaml)
    {
        var definition = Parse(yaml);

        Assert.Empty(YamlParsingHelper.FlattenJobs(definition).Where(stage => !PipelineDeploymentStages.Deploys(stage)).Select(stage => stage.Name));
        Assert.True(PipelineDeploymentStages.OpensWithDeployment(definition));
    }

    // A pipeline that builds first prepares its workspace like any other run, whether it deploys later or not.
    [Theory]
    [InlineData(NightlyYaml)]
    [InlineData(CiYaml)]
    public void D21_27_APipelineThatBuildsFirst_DoesNotOpenWithADeployment(string yaml) =>
        Assert.False(PipelineDeploymentStages.OpensWithDeployment(Parse(yaml)));

    [Fact]
    public void D21_27_OnlyTheStagesAfterTheLaunchApproval_ChangeTheHost()
    {
        var changing = YamlParsingHelper.FlattenJobs(Parse(DeployYaml)).Where(PipelineDeploymentStages.ChangesHost).Select(stage => stage.Name);

        Assert.Equal(["Approve the release", "Prepare host", "Up", "Confirm", "Rollback"], changing);
    }

    [Theory]
    [InlineData("deploy", "restore-artifacts", null, null, false)]
    [InlineData("deploy", "artifacts", null, null, false)]
    [InlineData("deploy", "restore-artifacts", null, true, true)] // the author knows better
    [InlineData("deploy", null, null, null, true)] // a script may do anything
    [InlineData("deploy", null, null, false, false)]
    [InlineData("deploy", "smoke", null, null, true)]
    [InlineData("deploy", "apache-config", null, false, true)] // the type says it, whatever the stage declares
    [InlineData("deploy", "bluegreen-switch", null, false, true)]
    [InlineData("deploy", null, "start", false, true)]
    [InlineData("build", null, null, null, false)] // not a deployment
    [InlineData("build", null, null, true, false)]
    public void D21_27_AStageChangesTheHost_ByTheTypesOfItsStepsOrItsDeclaration(
        string executionRole, string? stepType, string? deploymentRole, bool? declared, bool changes)
    {
        var stage = Stage(deploymentRole, stepType: stepType, executionRole: executionRole) with { ChangesHost = declared };

        Assert.Equal(changes, PipelineDeploymentStages.ChangesHost(stage));
    }

    [Theory]
    [InlineData("verify-release-ancestry", false)]
    [InlineData("verify-delivery-promotion", false)]
    [InlineData("ensure-tls-certificates", true)]
    [InlineData("no-such-function", true)]
    public void D21_27_ACatalogFunction_ChangesTheHostWhenItActsOnADeployedEnvironment(string function, bool changes)
    {
        var stage = new PipelineStageDefinition
        {
            Name = "s",
            ExecutionRole = "deploy",
            Steps =
            [
                new PipelineStepDefinition { Name = "restore", Type = "restore-artifacts" },
                new PipelineStepDefinition { Name = "function", Type = PipelineFunctionCatalog.StepType, Function = function }
            ]
        };

        Assert.Equal(changes, PipelineDeploymentStages.ChangesHost(stage));
    }

    [Fact]
    public void D21_27_TheJobsOfAStage_InheritWhatItSaysOfTheHost()
    {
        var definition = Parse("""
            name: jobs
            stages:
              - name: Verify
                execution_role: deploy
                changes_host: false
                jobs:
                  - name: schema
                    steps: [{ name: read, shell: "true" }]
                  - name: ancestry
                    steps: [{ name: read, shell: "true" }]
            """);

        Assert.DoesNotContain(YamlParsingHelper.FlattenJobs(definition), PipelineDeploymentStages.ChangesHost);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("bluegreen-up", null, true)]
    [InlineData("apache-config", null, true)]
    [InlineData(null, "start", true)]
    public void D21_27_TheValidator_RefusesAStageThatDeniesTheChangeItMakes(string? stepType, string? deploymentRole, bool refused)
    {
        var definition = new PipelineYamlDefinition
        {
            Name = "p",
            Stages = [Stage(deploymentRole, stepType: stepType, executionRole: "deploy") with { Agent = "linux-01", ChangesHost = false }]
        };
        var errors = new List<string>();

        PipelineDefinitionValidator.ValidateStages(definition, errors, []);

        Assert.Equal(refused, errors.Exists(error => error.StartsWith("Stage 's': changes_host: false contradicts", StringComparison.Ordinal)));
    }

    private const string DeployYaml = """
        name: deploy-prod
        trigger: manual
        stages:
          - name: Restore candidate
            environment: prod
            execution_role: deploy
            steps:
              - { name: payload, type: restore-artifacts, artifact: ApplicationPayload-artifacts }
          - name: Verify candidate
            environment: prod
            execution_role: deploy
            changes_host: false
            depends_on: [Restore candidate]
            steps:
              - { name: read the live schema, shell: sh read-schema.sh }
          - name: Verify candidate contracts
            environment: prod
            execution_role: deploy
            depends_on: [Verify candidate]
            steps:
              - { name: ancestry, type: aetheus, function: verify-release-ancestry }
              - { name: promotion, type: aetheus, function: verify-delivery-promotion }
          - name: Approve the release
            environment: prod
            execution_role: deploy
            approval_timeout_minutes: 1440
            depends_on: [Verify candidate contracts]
            steps:
              - { name: record, shell: echo approved }
          - name: Prepare host
            environment: prod
            execution_role: deploy
            depends_on: [Approve the release]
            steps:
              - { name: prepare, shell: sh prepare.sh }
          - name: Up
            execution_role: deploy
            depends_on: [Prepare host]
            steps:
              - { name: up, type: bluegreen-up }
          - name: Confirm
            environment: prod
            execution_role: deploy
            approval_timeout_minutes: 7
            depends_on: [Up]
            steps:
              - { name: record, shell: echo confirmed }
          - name: Rollback
            execution_role: deploy
            condition: "failed()"
            depends_on: [Confirm]
            steps:
              - { name: rollback, type: bluegreen-rollback }
        """;

    private const string RevertYaml = """
        name: revert-prod
        trigger: manual
        stages:
          - name: Revert
            environment: prod
            execution_role: deploy
            steps:
              - { name: revert, type: bluegreen-revert }
          - name: Record release
            environment: prod
            execution_role: deploy
            depends_on: [Revert]
            steps:
              - { name: record, type: release }
        """;

    private const string NightlyYaml = """
        name: nightly
        stages:
          - name: Pin source
            execution_role: build
            steps:
              - { name: pin, shell: git rev-parse HEAD }
          - name: Run QA
            execution_role: build
            depends_on: [Pin source]
            steps:
              - { name: qa, type: trigger, pipeline: qa }
          - name: Up
            environment: qa
            execution_role: deploy
            depends_on: [Run QA]
            steps:
              - { name: up, type: bluegreen-up }
        """;

    private const string CiYaml = """
        name: ci
        stages:
          - name: Compile
            steps:
              - { name: compile, shell: dotnet build }
        """;
}
