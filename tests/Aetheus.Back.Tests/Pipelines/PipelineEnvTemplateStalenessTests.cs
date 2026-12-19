// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using System.Text.Json;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Recette R-63 (production incident of 2026-11-24): the configuration repository's environment sample, written once by
/// the setup wizard, had not gained the SMTP entries the project's own sample declared at the deployed commit, so the
/// SMTP password never reached the container. The launch and the dispatch refuse such a sample before the server is
/// touched; the configuration repository stays the file that is rendered.
/// </summary>
public class PipelineEnvTemplateStalenessTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string Path = ".pipeline/configs/env/production.env";
    private const string WizardSample = "APPNAME=#{APPNAME}#\nDB_PASSWORD=#{DB_PASSWORD}#\nDB_USER=#{DB_USER}#\nDEPLOY_ENV=#{DEPLOY_ENV}#\n";
    private const string SourceSample = WizardSample
        + "# Mail\nADMIN_EMAIL=#{ADMIN_EMAIL}#\nSMTP_HOST=#{SMTP_HOST}#\nSMTP_PORT=#{SMTP_PORT}#\n"
        + "SMTP_USER=#{SMTP_USER}#\nSMTP_PASSWORD=#{SMTP_PASSWORD}#\nSMTP_FROM=#{SMTP_FROM}#\n";

    private static readonly string[] SmtpEntries =
        ["ADMIN_EMAIL", "SMTP_HOST", "SMTP_PORT", "SMTP_USER", "SMTP_PASSWORD", "SMTP_FROM"];

    private readonly IPipelineGitService _git = Substitute.For<IPipelineGitService>();
    private readonly IProjectConfigRepositoryService _configRepository = Substitute.For<IProjectConfigRepositoryService>();
    private readonly IPipelineRepository _runs = Substitute.For<IPipelineRepository>();

    private static Dictionary<string, string> Values() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["APPNAME"] = "ats",
        ["DB_PASSWORD"] = "db-secret",
        ["DB_USER"] = "ats",
        ["DEPLOY_ENV"] = "production",
        ["ADMIN_EMAIL"] = "admin@example.test",
        ["SMTP_HOST"] = "smtp.example.test",
        ["SMTP_PORT"] = "587",
        ["SMTP_USER"] = "mailer",
        ["SMTP_PASSWORD"] = "smtp-secret",
        ["SMTP_FROM"] = "noreply@example.test",
        ["DEPLOY_ENV_SAMPLE"] = Path
    };

    /// <summary>Arranges what each repository holds; null means the file (or the configuration repository) is absent.</summary>
    private void Arrange(string? configured, string? source)
    {
        _configRepository.ReadFromConfigurationAsync(7, Path, Arg.Any<CancellationToken>())
            .Returns(configured is null ? null : new ProjectConfigFile("ats-config", configured));
        _git.ReadProjectConfigAtRevisionAsync(7, Path, Commit, Arg.Any<CancellationToken>(), 11).Returns(source);
        // ReadAsync's precedence, unchanged: the configuration repository first, else the source.
        _configRepository.ReadAsync(7, Path, Commit, 11, Arg.Any<CancellationToken>()).Returns(configured ?? source);
    }

    // --- Dispatch: the environment file preparer ---------------------------------------------------------------

    private async Task<EnvFilePreparation> PrepareAsync()
    {
        _runs.GetPipelineRunWithPipelineAsync(3, Arg.Any<CancellationToken>()).Returns(new PipelineRun
        {
            Id = 3,
            AdditionalVariablesJson = JsonSerializer.Serialize(
                new Dictionary<string, string> { [PipelineRunService.DefinitionCommitVariable] = Commit }),
            Pipeline = new Pipeline { Id = 4, ProjectId = 7, SourceRepositoryId = 11 }
        });
        var sut = new PipelineEnvFilePreparer(_runs, _configRepository, Substitute.For<ISecretMaskingService>(), _git);
        return await sut.PrepareAsync(
            3, new PipelineStepDefinition { Name = "Run project production deployment commands", EnvTemplate = "$(DEPLOY_ENV_SAMPLE)" },
            Values(), new HashSet<string>(StringComparer.OrdinalIgnoreCase), TestContext.Current.CancellationToken);
    }

    private static string RenderedFile(EnvFilePreparation preparation) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(preparation.Variables![PipelineEnvFilePreparer.VariableName]));

    [Fact]
    public async Task PrepareAsync_ConfigRepositorySampleLacksSourceEntries_RefusesNamingEveryEntryTheRepositoryAndTheWayOut()
    {
        Arrange(WizardSample, SourceSample);

        var preparation = await PrepareAsync();

        Assert.Null(preparation.Variables);
        Assert.Equal(TaskFailureCodes.ConfigurationIncomplete, preparation.FailureCode);
        Assert.All(SmtpEntries, name => Assert.Contains($"'{name}'", preparation.Error, StringComparison.Ordinal));
        Assert.DoesNotContain("'DB_PASSWORD'", preparation.Error, StringComparison.Ordinal);
        Assert.Contains($"'{Path}' of the configuration repository 'ats-config'", preparation.Error, StringComparison.Ordinal);
        Assert.Contains($"at commit {Commit}", preparation.Error, StringComparison.Ordinal);
        Assert.Contains("add a NAME=#{NAME}# line for each of them", preparation.Error, StringComparison.Ordinal);
    }

    // Production incident of 2026-12-01 (Wordmorrow deploy-prod run 4466): the project renamed ENV=#{DEPLOY_ENV}# to
    // APP_ENV=#{DEPLOY_ENV}#, its Compose file requires ${APP_ENV:?}, and the configuration repository kept the old name.
    // The placeholders were identical, so only the variable names tell the two samples apart.
    private const string RenamedSource = "APPNAME=#{APPNAME}#\nAPP_ENV=#{DEPLOY_ENV}#\n";
    private const string RenamedConfigured = "APPNAME=#{APPNAME}#\nENV=#{DEPLOY_ENV}#\n";

    [Fact]
    public async Task PrepareAsync_SourceRenamedAVariableWithTheSamePlaceholder_RefusesNamingTheVariable()
    {
        Arrange(RenamedConfigured, RenamedSource);

        var preparation = await PrepareAsync();

        Assert.Null(preparation.Variables);
        Assert.Equal(TaskFailureCodes.ConfigurationIncomplete, preparation.FailureCode);
        Assert.Contains("'APP_ENV'", preparation.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("'ENV'", preparation.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("'DEPLOY_ENV'", preparation.Error, StringComparison.Ordinal);
        Assert.Contains($"'{Path}' of the configuration repository 'ats-config'", preparation.Error, StringComparison.Ordinal);
        Assert.Contains("then launch again", preparation.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindProblemsAsync_SourceRenamedAVariableWithTheSamePlaceholder_RefusesTheLaunchNamingTheVariable()
    {
        Arrange(RenamedConfigured, RenamedSource);

        var problem = Assert.Single((await PreflightAsync()).Problems);

        Assert.Equal(PipelineProblemCodes.EnvTemplateStaleInConfigRepository, problem.Code);
        Assert.Equal("'APP_ENV'", problem.Parameters["variables"]);
        Assert.Contains("then launch again", problem.English, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrepareAsync_ConfigRepositoryOnlyVariableWithAKnownPlaceholder_IsFine()
    {
        Arrange(RenamedSource + "LEGACY_ENV=#{DEPLOY_ENV}#\n", RenamedSource);

        var preparation = await PrepareAsync();

        Assert.Null(preparation.Error);
        Assert.Contains("LEGACY_ENV=\"production\"", RenderedFile(preparation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrepareAsync_CommentsAndBlankLinesOfTheSource_AreNotVariables()
    {
        // A commented-out assignment and blank lines in the source declare nothing the configuration repository needs.
        Arrange(RenamedSource, "# APP_DEBUG=true\n\n   \n  # OLD_NAME=#{DEPLOY_ENV}#\n" + RenamedSource + "\n");

        var preparation = await PrepareAsync();

        Assert.Null(preparation.Error);
        Assert.Contains("APP_ENV=\"production\"", RenderedFile(preparation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrepareAsync_SameEntriesInBoth_RendersTheConfigRepositoryFile()
    {
        // Same names, a different order and comment: only the entries count.
        Arrange("# kept by hand\n" + SourceSample.Replace("APPNAME=#{APPNAME}#\n", "", StringComparison.Ordinal) + "APPNAME=#{APPNAME}#\n", SourceSample);

        var preparation = await PrepareAsync();

        Assert.Null(preparation.Error);
        Assert.Contains("SMTP_PASSWORD=\"smtp-secret\"", RenderedFile(preparation), StringComparison.Ordinal);
        Assert.Contains("# kept by hand", RenderedFile(preparation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrepareAsync_ConfigRepositoryDeclaresMore_IsFineAndItsFileWins()
    {
        Arrange(SourceSample + "EXTRA_ONLY_HERE=#{APPNAME}#-extra\n", WizardSample);

        var preparation = await PrepareAsync();

        Assert.Null(preparation.Error);
        Assert.Contains("EXTRA_ONLY_HERE=\"ats-extra\"", RenderedFile(preparation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrepareAsync_SourceHasNoSuchFile_RendersTheConfigRepositoryFileAsBefore()
    {
        Arrange(WizardSample, source: null);

        var preparation = await PrepareAsync();

        Assert.Null(preparation.Error);
        Assert.Contains("DB_PASSWORD=\"db-secret\"", RenderedFile(preparation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrepareAsync_NoConfigRepositoryFile_RendersTheSourceAsBefore()
    {
        Arrange(configured: null, SourceSample);

        var preparation = await PrepareAsync();

        Assert.Null(preparation.Error);
        Assert.Contains("SMTP_PASSWORD=\"smtp-secret\"", RenderedFile(preparation), StringComparison.Ordinal);
    }

    // --- Launch: the configuration template preflight ------------------------------------------------------------

    private const string DeployYaml = """
        name: deploy-prod
        trigger: manual
        variables:
          DEPLOY_ENV_SAMPLE: ".pipeline/configs/env/production.env"
          DEPLOY_STRATEGY: replace
        stages:
          - name: Deploy
            agent: linux-01
            condition: "ne(variables['DEPLOY_STRATEGY'], 'bluegreen')"
            steps:
              - name: Run project production deployment commands
                shell: echo "$AETHEUS_ENV_FILE_B64" | base64 -d > .env
                env_template: "$(DEPLOY_ENV_SAMPLE)"
          - name: Prepare host
            agent: linux-01
            condition: "eq(variables['DEPLOY_STRATEGY'], 'bluegreen')"
            steps:
              - name: Unpack the release and render the environment file
                shell: echo "$AETHEUS_ENV_FILE_B64" | base64 -d > .env
                env_template: "$(DEPLOY_ENV_SAMPLE)"
        """;

    private Task<PipelineConfigTemplateFindings> PreflightAsync() =>
        new PipelineConfigTemplatePreflight(_git, _configRepository).FindProblemsAsync(
            YamlParsingHelper.ParseAndValidate(DeployYaml)!,
            new Dictionary<string, string> { ["DEPLOY_STRATEGY"] = "replace" },
            7, Commit, 11, TestContext.Current.CancellationToken);

    [Fact]
    public async Task FindProblemsAsync_StaleConfigRepositorySample_RefusesTheLaunchWithEveryMissingEntry()
    {
        Arrange(WizardSample, SourceSample);

        var findings = await PreflightAsync();

        var problem = Assert.Single(findings.Problems);
        Assert.Equal(PipelineProblemCodes.EnvTemplateStaleInConfigRepository, problem.Code);
        Assert.Equal(string.Join(", ", SmtpEntries.Select(name => $"'{name}'")), problem.Parameters["variables"]);
        Assert.Equal("ats-config", problem.Parameters["repository"]);
        Assert.Equal(Path, problem.Parameters["path"]);
        // Only the step certain to run on a replace deployment: the blue-green step is off on this launch.
        Assert.Equal("'Run project production deployment commands'", problem.Parameters["steps"]);
        Assert.Contains("then launch again", problem.English, StringComparison.Ordinal);
        Assert.Empty(findings.Warnings);
    }

    [Fact]
    public async Task FindProblemsAsync_UpToDateOrRicherConfigRepositorySample_NoProblem()
    {
        Arrange(SourceSample + "EXTRA=#{APPNAME}#\n", SourceSample);

        Assert.Empty((await PreflightAsync()).Problems);
    }

    [Fact]
    public async Task FindProblemsAsync_SourceWithoutTheFileOrNoConfigRepositoryFile_NoProblem()
    {
        Arrange(WizardSample, source: null);
        Assert.Empty((await PreflightAsync()).Problems);

        Arrange(configured: null, SourceSample);
        Assert.Empty((await PreflightAsync()).Problems);
    }
}
