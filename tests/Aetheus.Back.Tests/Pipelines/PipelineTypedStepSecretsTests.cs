// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.AiTasks;
using Aetheus.Back.Components.AppMonitoring;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Who receives a Vault secret of a run when a step is typed (R-23, finding M3 of the security review): the step
/// receives the secrets it declares and no other, through the real dispatcher and the real function, dotnet-test and
/// host (smoke, blue-green) factories. Variables that are not Vault secrets are never touched.
/// </summary>
public sealed class PipelineTypedStepSecretsTests
{
    private const string EncryptedPrefix = "enc:";
    private const string Key = "SIGNING_PRIVATE_KEY";
    private const string Other = "OTHER_VAULT_SECRET";

    private static readonly string[] VaultSecrets = [Key, Other];

    private static Dictionary<string, string> RunVariables() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["WORKSPACE"] = "/w",
        ["PLAIN_VARIABLE"] = "library-value",
        [Key] = "key-material",
        [Other] = "other-material"
    };

    private static PipelineStepDefinition Function(Dictionary<string, string>? with = null, string[]? secrets = null) =>
        new()
        {
            Name = "Detect",
            Type = PipelineFunctionCatalog.StepType,
            Function = "detect-project-languages",
            With = with ?? [],
            Secrets = [.. secrets ?? []]
        };

    private static PipelineStepDefinition DotnetTest(string[]? secrets = null) =>
        new()
        {
            Name = "Unit tests",
            Type = "dotnet-test",
            TestProject = "tests/App.Tests",
            ResultsDirectory = "results",
            StatusVariable = "UNIT_STATUS",
            Secrets = [.. secrets ?? []]
        };

    // --- type: aetheus ---

    [Fact]
    public async Task AFunctionStep_ReceivesTheSecretItsWithValueReferences_AndNotTheOtherVaultSecret()
    {
        var run = await DispatchAsync(Function(new() { ["root"] = "$(" + Key + ")" }));

        Assert.Equal("key-material", run.Environment[Key]);
        Assert.DoesNotContain(Other, run.Environment.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("library-value", run.Environment["PLAIN_VARIABLE"]);
        Assert.Equal("/w", run.Environment["WORKSPACE"]);
        Assert.Equal("7", run.Environment["AETHEUS_RUN_ID"]);
    }

    [Fact]
    public async Task AFunctionStep_ReceivesTheSecretAWithValueIsExactlyTheNameOf_TheKeyVariableForm()
    {
        var run = await DispatchAsync(Function(new() { ["root"] = Key }));

        Assert.Equal("key-material", run.Environment[Key]);
        Assert.DoesNotContain(Other, run.Environment.Keys, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AWithValueThatMerelyContainsAName_DoesNotDeclareTheSecret()
    {
        // The short names are the risk: a path, a prefix or a word inside a value is not a reference.
        var run = await DispatchAsync(
            Function(new() { ["root"] = "src/" + Key + "_DIR/" + Other[..5] }));

        Assert.All(VaultSecrets, secret => Assert.DoesNotContain(secret, run.Environment.Keys, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AFunctionStep_ReceivesTheSecretsItsOwnSecretsListDeclares_AndNoOther()
    {
        var run = await DispatchAsync(Function(secrets: [Other]));

        Assert.Equal("other-material", run.Environment[Other]);
        Assert.DoesNotContain(Key, run.Environment.Keys, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AFunctionStepThatDeclaresNothing_ReceivesNoVaultSecretAtAll()
    {
        var run = await DispatchAsync(Function());

        Assert.All(VaultSecrets, secret => Assert.DoesNotContain(secret, run.Environment.Keys, StringComparer.OrdinalIgnoreCase));
        Assert.Equal("library-value", run.Environment["PLAIN_VARIABLE"]);
    }

    // --- type: dotnet-test ---

    [Fact]
    public async Task ADotnetTestStep_ReceivesNoVaultSecretByDefault_ButKeepsItsOrdinaryVariables()
    {
        var run = await DispatchAsync(DotnetTest());

        Assert.All(VaultSecrets, secret => Assert.DoesNotContain(secret, run.Environment.Keys, StringComparer.OrdinalIgnoreCase));
        Assert.Equal("library-value", run.Environment["PLAIN_VARIABLE"]);
        Assert.Equal("results", run.Environment[PipelineDotnetTestVariables.ResultsDirectory]);
    }

    [Fact]
    public async Task ADotnetTestStep_ReceivesTheSecretItsSecretsListDeclares_AndNoOther()
    {
        var run = await DispatchAsync(DotnetTest([Key]));

        Assert.Equal("key-material", run.Environment[Key]);
        Assert.DoesNotContain(Other, run.Environment.Keys, StringComparer.OrdinalIgnoreCase);
    }

    // --- type: substitute ---

    [Fact]
    public async Task ASubstituteStep_ReceivesNoVaultSecretUnlessItDeclaresIt()
    {
        var undeclared = await DispatchAsync(new PipelineStepDefinition
        { Name = "Substitute", Type = "substitute", TargetFiles = ["app.json"] });
        var declared = await DispatchAsync(new PipelineStepDefinition
        { Name = "Substitute", Type = "substitute", TargetFiles = ["app.json"], Secrets = [Key] });

        Assert.All(VaultSecrets, secret => Assert.DoesNotContain(secret, undeclared.Environment.Keys, StringComparer.OrdinalIgnoreCase));
        Assert.Equal("key-material", declared.Environment[Key]);
        Assert.DoesNotContain(Other, declared.Environment.Keys, StringComparer.OrdinalIgnoreCase);
    }

    // --- shell: unchanged ---

    [Fact]
    public async Task AShellStep_KeepsTheExistingRule_ASecretItsTextNamesIsKept_TheOtherIsNot()
    {
        var run = await DispatchAsync(new PipelineStepDefinition { Name = "Shell", Shell = "echo \"$" + Key + "\" | wc -c" });

        Assert.Equal("key-material", run.Environment[Key]);
        Assert.DoesNotContain(Other, run.Environment.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Empty(run.Task.Logs);
    }

    // --- smoke and blue-green, through the real host factory ---

    [Fact]
    public async Task ASmokeStep_KeepsItsBrowserSuiteCredentials_AndLosesAnUndeclaredVaultSecret()
    {
        var variables = RunVariables();
        variables["AETHEUS_SMOKE_ADMIN_USER"] = "smoke-admin";
        variables["AETHEUS_SMOKE_ADMIN_PASSWORD"] = "smoke-pwd";
        var run = await DispatchAsync(
            new PipelineStepDefinition { Name = "Probe", Type = "smoke", Origin = "https://app.example.com" },
            variables, [.. VaultSecrets, "AETHEUS_SMOKE_ADMIN_USER", "AETHEUS_SMOKE_ADMIN_PASSWORD"]);

        Assert.Equal("smoke-admin", run.Environment["AETHEUS_SMOKE_ADMIN_USER"]);
        Assert.Equal("smoke-pwd", run.Environment["AETHEUS_SMOKE_ADMIN_PASSWORD"]);
        Assert.All(VaultSecrets, secret => Assert.DoesNotContain(secret, run.Environment.Keys, StringComparer.OrdinalIgnoreCase));
        Assert.Equal("library-value", run.Environment["PLAIN_VARIABLE"]);
    }

    [Fact]
    public async Task ABlueGreenUpStep_KeepsTheComposeEnvVariablesItForwardsByName_AndLosesTheSecretEnvironment()
    {
        var variables = RunVariables();
        var run = await DispatchAsync(
            new PipelineStepDefinition
            {
                Name = "Up",
                Type = "bluegreen-up",
                Project = "aetheus-demo",
                StateDir = "/var/lib/aetheus-demo",
                EnvFile = "/var/lib/aetheus-demo/.env-demo",
                ComposeFiles = "deploy/compose/base.yml",
                Ports = "10029,10030,10031,10032",
                Revision = "deadbeef",
                ComposeEnv = Other
            },
            variables, VaultSecrets);

        Assert.Equal("other-material", run.Environment[BlueGreenStepBinding.ComposeEnvPrefix + Other]);
        Assert.All(VaultSecrets, secret => Assert.DoesNotContain(secret, run.Environment.Keys, StringComparer.OrdinalIgnoreCase));
        Assert.Equal("library-value", run.Environment["PLAIN_VARIABLE"]);
        Assert.Equal("/var/lib/aetheus-demo", run.Environment["AETHEUS_BG_STATE_DIR"]);
    }

    // --- the step log says what was not passed, never a value ---

    [Fact]
    public async Task AStepThatLostSecrets_NamesThemInItsLog_WithoutAnyValue()
    {
        var run = await DispatchAsync(Function());

        var log = Assert.Single(run.Task.Logs);
        Assert.Contains(Key, log.Message, StringComparison.Ordinal);
        Assert.Contains(Other, log.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("key-material", log.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("other-material", log.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStepThatDeclaresEverySecret_HasNoSecretsLogLine()
    {
        var run = await DispatchAsync(DotnetTest([Key, Other]));

        Assert.Empty(run.Task.Logs);
    }

    // --- the declaration itself ---

    [Fact]
    public void AFunctionThatDeclaresASecret_KeepsIt_AndTheOthersAreRemoved()
    {
        // The declaration is proved here on a descriptor of the test; the signer of the agent release declares its
        // private key the same way, proved through the real dispatcher by the SignAgentRelease tests below.
        var function = new PipelineFunctionDescriptor(
            "signer", PipelineFunctionAccess.Build, "Signs.", [], [])
        { Secrets = [Key.ToLowerInvariant()] };

        var scoped = PipelineTypedStepSecrets.ScopeTo(
            RunVariables(), new HashSet<string>(VaultSecrets, StringComparer.Ordinal), function.Secrets);

        Assert.Equal("key-material", scoped.Environment[Key]);
        Assert.DoesNotContain(Other, scoped.Environment.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal([Other], scoped.Removed);
        Assert.Equal("library-value", scoped.Environment["PLAIN_VARIABLE"]);
    }

    [Fact]
    public void ADescriptorSecret_IsAValidEnvironmentVariableName()
    {
        var function = new PipelineFunctionDescriptor(
            "signer", PipelineFunctionAccess.Build, "Signs.", [], [])
        { Secrets = ["AGENT_SIGNING_PRIVATE_KEY"] };

        Assert.All(function.Secrets, name => Assert.Matches("^[A-Z_][A-Z0-9_]*$", name));
        Assert.All(PipelineFunctionCatalog.All.SelectMany(catalogFunction => catalogFunction.Secrets),
            name => Assert.Matches("^[A-Z_][A-Z0-9_]*$", name));
    }

    [Fact]
    public void AVariableThatIsNotAVaultSecret_IsNeverRemoved_EvenWhenItsNameLooksSecret()
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["DB_PASSWORD"] = "from-a-library",
            [Other] = "vault"
        };

        var scoped = PipelineTypedStepSecrets.ScopeTo(
            environment, new HashSet<string>([Other], StringComparer.Ordinal), []);

        Assert.Equal("from-a-library", scoped.Environment["DB_PASSWORD"]);
        Assert.False(scoped.Environment.ContainsKey(Other));
    }

    [Theory]
    [InlineData("smoke", true)]
    [InlineData("dotnet-test", true)]
    [InlineData("scanner", true)]
    [InlineData("bluegreen-up", true)]
    [InlineData("aetheus", true)]
    [InlineData("substitute", true)]
    [InlineData("trigger", false)]
    [InlineData("advance-branch", false)]
    [InlineData("publish-observability", false)]
    [InlineData("no-such-type", false)]
    [InlineData(null, false)]
    public void TheRuleAppliesToTypedAgentSteps_NotToShellSteps_NorToTheTypesLeftAsTheyAre(string? type, bool applies)
    {
        Assert.Equal(applies, PipelineTypedStepSecrets.Applies(new PipelineStepDefinition { Name = "s", Type = type }));
    }

    [Fact]
    public void TheSmokeStepDeclaresItsBrowserSuiteCredentials_TheNightlyQaVaultFeedsThem()
    {
        var declared = PipelineTypedStepSecrets.Declared(new PipelineStepDefinition { Name = "s", Type = "smoke" });

        Assert.Equal(["AETHEUS_SMOKE_ADMIN_USER", "AETHEUS_SMOKE_ADMIN_PASSWORD"], declared.Order(StringComparer.Ordinal).Reverse());
    }

    // --- the agent release signer (ADR-063), through the real dispatcher and the real catalog ---

    private const string SigningKey = "AGENT_SIGNING_PRIVATE_KEY";

    private static Dictionary<string, string> SignerRunVariables()
    {
        var variables = RunVariables();
        variables[SigningKey] = "signing-key-material";
        return variables;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheAgentReleaseSigner_KeepsTheSigningKey_AndLosesAnotherVaultSecretOfTheRun(bool checkOnly)
    {
        // Both forms of the step run by aetheus-agent and aetheus-release-fast: the early check and the signature.
        var with = checkOnly
            ? new Dictionary<string, string> { ["check_only"] = "true" }
            : new Dictionary<string, string> { ["directory"] = ".pipeline-artifacts/agent-release" };
        var run = await DispatchAsync(
            new PipelineStepDefinition
            { Name = "Sign", Type = PipelineFunctionCatalog.StepType, Function = "sign-agent-release", With = with },
            SignerRunVariables(), [SigningKey, Other]);

        Assert.Equal("signing-key-material", run.Environment[SigningKey]);
        Assert.DoesNotContain(Other, run.Environment.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("library-value", run.Environment["PLAIN_VARIABLE"]);
    }

    [Fact]
    public async Task AnotherFunctionStepOfTheSameRun_DoesNotReceiveTheSigningKey()
    {
        var run = await DispatchAsync(Function(), SignerRunVariables(), [SigningKey, Other]);

        Assert.DoesNotContain(SigningKey, run.Environment.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(Other, run.Environment.Keys, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ADotnetTestStepOfTheSameRun_DoesNotReceiveTheSigningKey()
    {
        var run = await DispatchAsync(DotnetTest(), SignerRunVariables(), [SigningKey, Other]);

        Assert.DoesNotContain(SigningKey, run.Environment.Keys, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void OnlyTheSigner_DeclaresTheSigningKey()
    {
        var declaring = PipelineFunctionCatalog.All.Where(function => function.Secrets.Contains(SigningKey)).ToList();

        Assert.Equal(PipelineFunctionCatalog.SignAgentRelease, Assert.Single(declaring));
        Assert.Equal([SigningKey], PipelineFunctionCatalog.SignAgentRelease.Secrets);
    }

    // --- the secrets: list is validated at save time ---

    [Theory]
    [InlineData("shell step", null, "only valid on a typed step")]
    [InlineData("trigger", "trigger", "no effect")]
    public void ASecretsListWhereItCouldNeverTakeEffect_IsRefused(string name, string? type, string expected)
    {
        var errors = new List<string>();

        PipelineStepSecretsValidator.Validate(
            errors, new PipelineStepDefinition { Name = name, Type = type, Shell = "echo", Secrets = [Key] }, "stage 'S'");

        Assert.Contains(errors, error => error.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void ABadSecretName_ADuplicateAndTooManyEntries_AreRefused()
    {
        var errors = new List<string>();
        var step = new PipelineStepDefinition
        {
            Name = "Tests",
            Type = "dotnet-test",
            Secrets = ["bad name", Key, Key.ToLowerInvariant(), .. Enumerable.Range(0, 40).Select(i => "S" + i)]
        };

        PipelineStepSecretsValidator.Validate(errors, step, "stage 'S'");

        Assert.Contains(errors, error => error.Contains("'bad name'", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("twice", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("more than the 32", StringComparison.Ordinal));
    }

    [Fact]
    public void ASecretsListOnATypedStep_PassesValidation_AndParsesFromYaml()
    {
        const string yaml = """
            name: tests
            stages:
              - name: Test
                agent: linux-01
                steps:
                  - name: Unit tests
                    type: dotnet-test
                    test_project: tests/App.Tests
                    results_directory: results
                    status_variable: UNIT_STATUS
                    secrets: [DB_PASSWORD, API_TOKEN]
            """;

        var definition = YamlParsingHelper.ParseAndValidate(yaml)!;
        var errors = new List<string>();
        PipelineDefinitionValidator.ValidateStages(definition, errors, []);

        Assert.Equal(["DB_PASSWORD", "API_TOKEN"], YamlParsingHelper.FlattenJobs(definition).Single().Steps.Single().Secrets);
        Assert.DoesNotContain(errors, error => error.Contains("secrets", StringComparison.OrdinalIgnoreCase));
    }

    // --- harness ---

    private sealed record Dispatched(ServerTask Task, Dictionary<string, string> Environment);

    private static Task<Dispatched> DispatchAsync(PipelineStepDefinition step) =>
        DispatchAsync(step, RunVariables(), VaultSecrets);

    private static async Task<Dispatched> DispatchAsync(
        PipelineStepDefinition step, Dictionary<string, string> variables, string[] secretKeys)
    {
        var tracked = new List<ServerTask>();
        var repository = Substitute.For<IPipelineRepository>();
        repository.When(repo => repo.TrackTask(Arg.Any<ServerTask>())).Do(call => tracked.Add(call.Arg<ServerTask>()));
        repository.GetAllActiveRunIdsAsync(Arg.Any<CancellationToken>()).Returns([7]);
        var encryption = Substitute.For<IEncryptionService>();
        encryption.EncryptValue(Arg.Any<string>()).Returns(call => EncryptedPrefix + call.Arg<string>());
        encryption.DecryptValue(Arg.Any<string>()).Returns(call => call.Arg<string>()[EncryptedPrefix.Length..]);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Deployment:BootstrapIdentityKey"] = new string('k', 48) }).Build();
        var builder = new PipelineStepTaskBuilder(repository, encryption, NullLogger<PipelineStepTaskBuilder>.Instance);
        var hostTasks = new PipelineHostOperationTaskFactory(
            repository, Substitute.For<IPipelineGitService>(), encryption, Substitute.For<ISecretMaskingService>(),
            configuration, Substitute.For<IAppDeployEnvProvider>(), NullLogger<PipelineHostOperationTaskFactory>.Instance,
            TimeProvider.System);
        var dispatcher = new PipelineStepTaskDispatcher(
            repository, Substitute.For<IPipelineDispatchServerResolver>(), builder,
            Substitute.For<IPipelineTriggerStepCoordinator>(), Substitute.For<IPipelineBranchAdvanceStep>(),
            Substitute.For<IPipelineAnalysisTaskFactory>(), new PipelineDotnetTestTaskFactory(builder),
            new PipelineFunctionTaskFactory(builder, TimeProvider.System), Substitute.For<IPipelineGateStatusTaskFactory>(),
            Substitute.For<IPipelineDeploymentTaskFactory>(), hostTasks,
            Substitute.For<IPipelineArtifactTaskFactory>(), Substitute.For<IPipelineScannerTaskFactory>(),
            Substitute.For<IAiTaskService>(), encryption, Substitute.For<IAppDeployEnvProvider>(),
            configuration, Substitute.For<ISecretMaskingService>(), TimeProvider.System,
            NullLogger<PipelineStepTaskDispatcher>.Instance);
        var stage = new PipelineStageDefinition { Name = "Build", Agent = "linux-01", Steps = [step] };
        var stepRun = new PipelineStepRun { Id = 3, PipelineRunId = 7, StageName = "Build", StepName = step.Name };
        var server = new Server { Id = 5, Name = "runner", OsType = OsType.Linux, OrganizationId = 1 };

        var refusal = await dispatcher.CreateTasksForStageAsync(
            7, server, [stepRun], stage, variables, [], false,
            new HashSet<string>(secretKeys, StringComparer.OrdinalIgnoreCase),
            organizationId: 1, projectId: 2, Substitute.For<IPipelineChildRunLauncher>(),
            TestContext.Current.CancellationToken);

        Assert.Null(refusal);
        Assert.Equal(TaskExecutionStatus.Assigned, stepRun.Status);
        var task = Assert.Single(tracked);
        return new Dispatched(task, JsonSerializer.Deserialize<Dictionary<string, string>>(
            task.EnvironmentVariables[EncryptedPrefix.Length..])!);
    }
}
