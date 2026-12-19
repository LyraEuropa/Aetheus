// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// The system steps (clone/prepare and cleanup) never receive a Vault secret of the run (R-23, finding M3 of the
/// security review): they read the repository, the commit, the history depth and the clone credentials the control
/// plane mints, and the workspace. Variables that are not Vault secrets are handed over as before.
/// </summary>
public sealed class PipelineSystemTaskSecretsTests
{
    private const int RunId = 12;
    private const string EncryptedPrefix = "enc:";
    private const string CloneBase = "https://aetheus.example.com";

    private readonly IPipelineRepository _repo = Substitute.For<IPipelineRepository>();
    private readonly List<ServerTask> _tracked = [];

    [Fact]
    public async Task TheCleanup_ReceivesNoVaultSecret_ButKeepsTheWorkspaceAndTheOrdinaryVariables()
    {
        var env = await DispatchAsync(PipelineRunHelpers.SystemCleanupStage, repositoryUrl: null);

        Assert.DoesNotContain("VAULT_SECRET", env.Keys);
        Assert.DoesNotContain("ALIASED_SECRET", env.Keys);
        Assert.Equal("library-value", env["PLAIN_VARIABLE"]);
        Assert.False(string.IsNullOrEmpty(env["WORKSPACE"]));
    }

    [Fact]
    public async Task ThePrepareWithoutARepository_ReceivesNoVaultSecret()
    {
        var env = await DispatchAsync(PipelineRunHelpers.SystemPrepareStage, repositoryUrl: null);

        Assert.DoesNotContain("VAULT_SECRET", env.Keys);
        Assert.Equal("library-value", env["PLAIN_VARIABLE"]);
    }

    [Fact]
    public async Task TheCloneOfAnExternalRepository_ReceivesNoVaultSecret_NorAVaultSecretNamedLikeTheCloneCredentials()
    {
        var env = await DispatchAsync(
            PipelineRunHelpers.SystemPrepareStage, "https://git.example.org/team/app.git",
            extraSecrets: new() { ["GIT_USERNAME"] = "vault-user", ["GIT_PASSWORD"] = "vault-password" });

        Assert.DoesNotContain("VAULT_SECRET", env.Keys);
        Assert.DoesNotContain("GIT_USERNAME", env.Keys);
        Assert.DoesNotContain("GIT_PASSWORD", env.Keys);
        Assert.Equal("library-value", env["PLAIN_VARIABLE"]);
    }

    [Fact]
    public async Task TheCloneOfTheInternalMirror_GetsTheCloneCredentialsTheControlPlaneMints_NotTheVaultOnes()
    {
        var env = await DispatchAsync(
            PipelineRunHelpers.SystemPrepareStage, CloneBase + "/git/2/app.git",
            extraSecrets: new() { ["GIT_USERNAME"] = "vault-user", ["GIT_PASSWORD"] = "vault-password" });

        Assert.DoesNotContain("VAULT_SECRET", env.Keys);
        Assert.StartsWith("aetheus-run-" + RunId, env["GIT_USERNAME"], StringComparison.Ordinal);
        Assert.NotEqual("vault-password", env["GIT_PASSWORD"]);
        Assert.NotEqual("vault-user", env["GIT_USERNAME"]);
    }

    private async Task<Dictionary<string, string>> DispatchAsync(
        string stage, string? repositoryUrl, Dictionary<string, string>? extraSecrets = null)
    {
        _repo.GetPipelineRunWithPipelineAsync(RunId, Arg.Any<CancellationToken>()).Returns(new PipelineRun
        {
            Id = RunId,
            RepositoryUrl = repositoryUrl,
            Pipeline = new Pipeline { Name = "CI", ProjectId = 2 }
        });
        _repo.FindAnyOnlineRunnerAsync(Arg.Any<int?>(), Arg.Any<OsType>(), Arg.Any<CancellationToken>())
            .Returns(new Server { Id = 3, Name = "runner", Hostname = "runner", OsType = OsType.Linux });
        _repo.When(repo => repo.TrackTask(Arg.Any<ServerTask>())).Do(call => _tracked.Add(call.Arg<ServerTask>()));
        var encryption = Substitute.For<IEncryptionService>();
        encryption.EncryptValue(Arg.Any<string>()).Returns(call => EncryptedPrefix + call.Arg<string>());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GitLight:CloneBaseUrl"] = CloneBase,
            ["GitLight:RunTokenKey"] = new string('t', 48)
        }).Build();
        var factory = new PipelineSystemTaskFactory(
            _repo, Substitute.For<IPipelineDispatchServerResolver>(), Substitute.For<IPipelineRunFinalizer>(),
            Substitute.For<IPipelineRunDefinitionParser>(), Substitute.For<IPipelineVariableResolver>(),
            Substitute.For<ISecretMaskingService>(), Substitute.For<IAuditService>(), encryption, configuration,
            TimeProvider.System, NullLogger<PipelineSystemTaskFactory>.Instance);
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PLAIN_VARIABLE"] = "library-value",
            ["VAULT_SECRET"] = "vault-material",
            ["ALIASED_SECRET"] = "aliased-material"
        };
        var secretKeys = new HashSet<string>(["VAULT_SECRET", "ALIASED_SECRET"], StringComparer.Ordinal);
        foreach (var (name, value) in extraSecrets ?? [])
        {
            variables[name] = value;
            secretKeys.Add(name);
        }
        var step = new PipelineStepRun { Id = 1, StageName = stage, StepName = "system", IsSystem = true };

        var dispatched = await factory.CreateSystemTasksAsync(
            RunId, [step], variables, secretKeys, new PipelineYamlDefinition(), organizationId: null, projectId: 2,
            completedStages: [], TestContext.Current.CancellationToken);

        Assert.True(dispatched);
        var task = Assert.Single(_tracked);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(
            task.EnvironmentVariables[EncryptedPrefix.Length..])!;
    }
}
