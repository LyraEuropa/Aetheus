// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Recette R-18: a project with user accounts (sign-up, password reset, an administrator) gets a green QA with no hand edit,
/// because the generic QA template provides, as a convention, a mail catcher beside the stack, the SMTP and administrator
/// values of the application and the matching variables of its browser tests. These tests run the template's own steps on a
/// real POSIX shell (the way <see cref="QaDefaultFailedTestRecapTests"/> runs its default), in a scratch workspace, with a
/// <c>docker</c> that records its arguments and answers like a daemon (and a <c>curl</c> that says the catcher is ready): they
/// prove what the steps do (which container is started, which values reach the application and the browser tests, what is
/// removed), not the real Docker daemon, which a real QA run proves. Nothing asserts on the YAML text itself.
/// </summary>
public sealed class QaMailCatcherAndAccountsTests
{
    private const string Prepare = "Write the disposable stack environment";
    private const string E2e = "Run the project's browser tests against V";
    private const string Teardown = "Destroy the disposable QA stack";
    private const string Stack = "atlas-qa-rollback-42";
    private const string ComposeFile = "docker-compose.yml";

    /// <summary>A Compose file as an application with accounts writes it: the SMTP and administrator names, some with a default
    /// (the QA values must win over it), and a secret and an environment name of the generic contract.</summary>
    private const string AccountsCompose = """
        services:
          back:
            image: atlas-back
            environment:
              SMTP_HOST: ${SMTP_HOST}
              SMTP_PORT: ${SMTP_PORT:-25}
              SMTP_FROM: ${SMTP_FROM}
              SMTP_STARTTLS: ${SMTP_STARTTLS:-true}
              SMTP_USER: ${SMTP_USER:-}
              SMTP_PASSWORD: ${SMTP_PASSWORD:-fallback}
              ADMIN_EMAIL: ${ADMIN_EMAIL:-}
              ADMIN_PASSWORD: ${ADMIN_PASSWORD:-}
              DB_PASSWORD: ${DB_PASSWORD}
              ENV: ${ENV}
        """;

    private static readonly PipelineYamlDefinition Template = YamlParsingHelper.Deserializer
        .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource("generic/application-qa.yaml"))!;

    private static string Variable(string name) => Template.Variables[name];

    /// <summary>The step succeeded; when it did not, its own error stream is the failure message.</summary>
    private static void AssertSucceeded((int ExitCode, string Output, string Errors) run) =>
        Assert.True(run.ExitCode == 0, $"Exit code {run.ExitCode}. Errors: {run.Errors}");

    private static string StepShell(string name) => YamlParsingHelper.FlattenJobs(Template)
        .SelectMany(stage => stage.Steps).Single(step => step.Name == name).Shell!;

    /// <summary>The environment of the QA steps that the pipeline engine provides: the template's own variables the step text names.</summary>
    private static Dictionary<string, string> StepEnvironment() => new(StringComparer.Ordinal)
    {
        ["APPLICATION_QA_MAIL_CATCHER"] = Variable("APPLICATION_QA_MAIL_CATCHER"),
        ["APPLICATION_QA_MAIL_IMAGE"] = Variable("APPLICATION_QA_MAIL_IMAGE"),
        ["APPLICATION_QA_ENV_ISOLATION"] = Variable("APPLICATION_QA_ENV_ISOLATION"),
        ["APPLICATION_QA_BROWSER_NET"] = Variable("APPLICATION_QA_BROWSER_NET"),
        ["APPLICATION_QA_BROWSER_FORWARDER"] = Variable("APPLICATION_QA_BROWSER_FORWARDER"),
        ["APPLICATION_QA_E2E_EVIDENCE"] = Variable("APPLICATION_QA_E2E_EVIDENCE"),
        ["QA_STACK"] = Stack,
        ["BUILD_BUILDID"] = "42",
        ["COMPOSE_FILE"] = ComposeFile
    };

    [Fact]
    public async Task Prepare_StartsTheCatcherBesideTheStack_OnADynamicHostPort_FromThePinnedImage()
    {
        using var workspace = await QaWorkspace.WithSealedSourceAsync(AccountsCompose);

        var run = await workspace.RunAsync(Prepare, StepEnvironment());

        AssertSucceeded(run);
        var started = Assert.Single(workspace.DockerCalls, call => call.StartsWith("run -d ", StringComparison.Ordinal));
        var image = Variable("APPLICATION_QA_MAIL_IMAGE");
        Assert.Matches(@"@sha256:[0-9a-f]{64}\z", image);
        Assert.EndsWith(" " + image, started, StringComparison.Ordinal);
        Assert.Contains($"--name {Stack}-mailcatcher ", started, StringComparison.Ordinal);
        Assert.Contains($"--label qa.mail-catcher={Stack} ", started, StringComparison.Ordinal);
        // The host port is Docker's to allocate (nothing before the container port), on the loopback only: several stacks share a host.
        Assert.Contains(" -p 127.0.0.1::8025 ", started, StringComparison.Ordinal);
        Assert.DoesNotMatch(@" -p \S*:\d+:8025 ", started);
        Assert.Contains($"port {Stack}-mailcatcher 8025/tcp", workspace.DockerCalls);
    }

    [Fact]
    public async Task Prepare_GivesTheApplicationTheCatcherAsItsSmtpServer_WhateverTheLibraryOrTheComposeDefaultSay()
    {
        using var workspace = await QaWorkspace.WithSealedSourceAsync(AccountsCompose);
        var environment = StepEnvironment();
        // What a library of the project (or its production values) would give: the QA values win over every one of them.
        environment["SMTP_HOST"] = "smtp.production.example";
        environment["SMTP_PORT"] = "587";
        environment["SMTP_FROM"] = "noreply@production.example";
        environment["SMTP_STARTTLS"] = "true";
        environment["SMTP_USER"] = "production-user";
        environment["SMTP_PASSWORD"] = "production-password";

        var run = await workspace.RunAsync(Prepare, environment);

        AssertSucceeded(run);
        var stack = workspace.EnvFile(".qa-env");
        Assert.Equal("qa-mailcatcher", stack["SMTP_HOST"]);
        Assert.Equal("1025", stack["SMTP_PORT"]);
        Assert.EndsWith(".test", stack["SMTP_FROM"], StringComparison.Ordinal);
        Assert.Equal("false", stack["SMTP_STARTTLS"]);
        Assert.Equal(string.Empty, stack["SMTP_USER"]);
        Assert.Equal(string.Empty, stack["SMTP_PASSWORD"]);
        Assert.DoesNotContain("production", workspace.Read(".qa-env"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prepare_GivesTheAdministratorAReservedAddressAndAThrowawayPassword_NeverPrinted_AndTheSameToTheBrowserTests()
    {
        using var workspace = await QaWorkspace.WithSealedSourceAsync(AccountsCompose);

        var run = await workspace.RunAsync(Prepare, StepEnvironment());

        AssertSucceeded(run);
        var stack = workspace.EnvFile(".qa-env");
        Assert.EndsWith(".test", stack["ADMIN_EMAIL"], StringComparison.Ordinal);
        Assert.True(stack["ADMIN_PASSWORD"].Length >= 16, "A drawn password, not an empty or fixed one.");
        Assert.DoesNotContain(stack["ADMIN_PASSWORD"], run.Output + run.Errors, StringComparison.Ordinal);
        // The browser tests get exactly what the application got, and the catcher's API where the host network reaches it.
        var browser = workspace.EnvFile(".qa-e2e-env");
        Assert.Equal(stack["ADMIN_EMAIL"], browser["QA_ADMIN_EMAIL"]);
        Assert.Equal(stack["ADMIN_PASSWORD"], browser["QA_ADMIN_PASSWORD"]);
        Assert.Equal("http://127.0.0.1:49153", browser["QA_MAIL_API_URL"]);
    }

    [Fact]
    public async Task Prepare_AnAdministratorTheProjectGivesInItsQaLibrary_IsTheOneUsed_ForTheApplicationAndTheBrowserTests()
    {
        using var workspace = await QaWorkspace.WithSealedSourceAsync(AccountsCompose);
        var environment = StepEnvironment();
        environment["ADMIN_EMAIL"] = "owner@qa.test";
        environment["ADMIN_PASSWORD"] = "Library-Value-1";

        var run = await workspace.RunAsync(Prepare, environment);

        AssertSucceeded(run);
        Assert.Equal("owner@qa.test", workspace.EnvFile(".qa-env")["ADMIN_EMAIL"]);
        Assert.Equal("Library-Value-1", workspace.EnvFile(".qa-env")["ADMIN_PASSWORD"]);
        Assert.Equal("owner@qa.test", workspace.EnvFile(".qa-e2e-env")["QA_ADMIN_EMAIL"]);
        Assert.Equal("Library-Value-1", workspace.EnvFile(".qa-e2e-env")["QA_ADMIN_PASSWORD"]);
    }

    /// <summary>The generic contract other projects rely on (Wordmorrow: an environment name receives qa, a password with no
    /// value a throwaway) is not touched by the mail and accounts names.</summary>
    [Fact]
    public async Task Prepare_KeepsTheGenericContractOfTheOtherNames()
    {
        using var workspace = await QaWorkspace.WithSealedSourceAsync(AccountsCompose);

        var run = await workspace.RunAsync(Prepare, StepEnvironment());

        AssertSucceeded(run);
        var stack = workspace.EnvFile(".qa-env");
        Assert.Equal("qa", stack["ENV"]);
        Assert.StartsWith("Qa1-", stack["DB_PASSWORD"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prepare_AnApplicationThatReadsNoSmtpName_GetsNone_ButItsBrowserTestsStillGetTheCatcherAndTheAccount()
    {
        using var workspace = await QaWorkspace.WithSealedSourceAsync("services:\n  back:\n    image: atlas-back\n    environment:\n      ENV: ${ENV}\n");

        var run = await workspace.RunAsync(Prepare, StepEnvironment());

        AssertSucceeded(run);
        var stack = workspace.EnvFile(".qa-env");
        Assert.DoesNotContain(stack.Keys, key => key.StartsWith("SMTP_", StringComparison.Ordinal) || key.StartsWith("ADMIN_", StringComparison.Ordinal));
        var browser = workspace.EnvFile(".qa-e2e-env");
        Assert.Equal(["QA_ADMIN_EMAIL", "QA_ADMIN_PASSWORD", "QA_MAIL_API_URL"], browser.Keys.Order(StringComparer.Ordinal));
        Assert.NotEmpty(browser["QA_ADMIN_PASSWORD"]);
    }

    [Fact]
    public async Task Prepare_ACatcherThatCannotStart_FailsTheStep_NeverAGreenWithoutMail()
    {
        using var workspace = await QaWorkspace.WithSealedSourceAsync(AccountsCompose);
        var environment = StepEnvironment();
        environment["FAKE_DOCKER_RUN_FAILS"] = "1";

        var run = await workspace.RunAsync(Prepare, environment);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("mail catcher", run.Errors, StringComparison.Ordinal);
        Assert.False(workspace.Exists(".qa-e2e-env"));
    }

    [Fact]
    public async Task AttachAndDetach_JoinTheCatcherToEveryComposeNetworkOfTheStack_AliasedForTheApplication()
    {
        using var workspace = await QaWorkspace.CreateAsync();

        var run = await workspace.RunScriptAsync(
            "STACK=" + Stack + "\n" + Variable("APPLICATION_QA_MAIL_CATCHER") + "\nqa_mail_detach\nqa_mail_attach\n", StepEnvironment());

        AssertSucceeded(run);
        Assert.Contains($"network ls -q --filter label=com.docker.compose.project={Stack}", workspace.DockerCalls);
        Assert.Contains($"network disconnect net1 {Stack}-mailcatcher", workspace.DockerCalls);
        Assert.Contains($"network connect --alias qa-mailcatcher net1 {Stack}-mailcatcher", workspace.DockerCalls);
        Assert.True(
            workspace.DockerCalls.ToList().FindIndex(call => call.StartsWith("network disconnect", StringComparison.Ordinal))
            < workspace.DockerCalls.ToList().FindIndex(call => call.StartsWith("network connect", StringComparison.Ordinal)),
            "Detached before the stack is brought up, attached after.");
    }

    [Theory]
    [InlineData("FAKE_NET_CONNECT_ERR", "Error response from daemon: endpoint with name atlas already exists in network atlas_default", "qa_mail_attach")]
    [InlineData("FAKE_NET_DISCONNECT_ERR", "Error response from daemon: container abc is not connected to network atlas_default", "qa_mail_detach")]
    public async Task AttachAndDetach_AnAlreadyAttachedOrAlreadyDetachedCatcher_IsNotAnError(string variable, string message, string function)
    {
        using var workspace = await QaWorkspace.CreateAsync();
        var environment = StepEnvironment();
        environment[variable] = message;

        var run = await workspace.RunScriptAsync("STACK=" + Stack + "\n" + Variable("APPLICATION_QA_MAIL_CATCHER") + "\n" + function + "\n", environment);

        AssertSucceeded(run);
    }

    [Theory]
    [InlineData("FAKE_NET_CONNECT_ERR", "qa_mail_attach", "could not join the network")]
    [InlineData("FAKE_NET_DISCONNECT_ERR", "qa_mail_detach", "could not leave the network")]
    public async Task AttachAndDetach_AnyOtherRefusal_FailsTheStepAndSaysWhy(string variable, string function, string expected)
    {
        using var workspace = await QaWorkspace.CreateAsync();
        var environment = StepEnvironment();
        environment[variable] = "Error response from daemon: permission denied";

        var run = await workspace.RunScriptAsync("STACK=" + Stack + "\n" + Variable("APPLICATION_QA_MAIL_CATCHER") + "\n" + function + "\n", environment);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(expected, run.Errors, StringComparison.Ordinal);
        Assert.Contains("permission denied", run.Errors, StringComparison.Ordinal);
    }

    private static Dictionary<string, string> E2eEnvironment(string commands, string? image)
    {
        var environment = StepEnvironment();
        environment["APPLICATION_QA_E2E_COMMANDS"] = commands;
        if (image is not null) environment["APPLICATION_QA_E2E_IMAGE"] = image;
        return environment;
    }

    private static async Task<QaWorkspace> WithPlaywrightSourceAsync()
    {
        var workspace = await QaWorkspace.CreateAsync();
        workspace.Write(".qa-v/package.json", "{ \"devDependencies\": { \"playwright\": \"1.0.0\" } }");
        workspace.Write(".qa-front-url", "http://127.0.0.1:23000");
        workspace.Write(".qa-e2e-env", "QA_MAIL_API_URL='http://127.0.0.1:49153'\nQA_ADMIN_EMAIL='qa-admin-42@qa.test'\nQA_ADMIN_PASSWORD='Qa1-secret-value'\n");
        return workspace;
    }

    [Fact]
    public async Task TheBrowserImage_ReceivesTheCatcherAndTheAdministratorByName_NeverByValue()
    {
        using var workspace = await WithPlaywrightSourceAsync();

        var run = await workspace.RunAsync(E2e, E2eEnvironment("true", "browser-image:test"));

        AssertSucceeded(run);
        var container = Assert.Single(workspace.DockerCalls, call => call.StartsWith("create --rm ", StringComparison.Ordinal));
        Assert.Contains(" --env QA_MAIL_API_URL --env QA_ADMIN_EMAIL --env QA_ADMIN_PASSWORD", container, StringComparison.Ordinal);
        Assert.DoesNotContain("Qa1-secret-value", container + run.Output + run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("qa-admin-42@qa.test", container, StringComparison.Ordinal);
        // The catcher's origin is never handed over as a value; its port is only the one the in-container forwarder listens on.
        Assert.DoesNotContain("http://127.0.0.1:49153", container, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCommandsOnTheAgent_ReadTheSameVariables()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        const string Commands = "printf '%s|%s|%s' \"$QA_MAIL_API_URL\" \"$QA_ADMIN_EMAIL\" \"$QA_ADMIN_PASSWORD\" > \"$QA_SOURCE/seen.txt\"";

        var run = await workspace.RunAsync(E2e, E2eEnvironment(Commands, image: null));

        AssertSucceeded(run);
        Assert.Equal("http://127.0.0.1:49153|qa-admin-42@qa.test|Qa1-secret-value", workspace.Read(".qa-v/seen.txt"));
    }

    /// <summary>Wordmorrow QA run 4041: a build on the agent must not reach the shared compiler server or reused MSBuild nodes.</summary>
    [Fact]
    public async Task TheCommandsOnTheAgent_BuildInTheirOwnCompilerProcesses()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        const string Commands = "printf '%s|%s|%s' \"$UseSharedCompilation\" \"$MSBUILDDISABLENODEREUSE\" \"$DOTNET_CLI_USE_MSBUILD_SERVER\" > \"$QA_SOURCE/seen.txt\"";

        var run = await workspace.RunAsync(E2e, E2eEnvironment(Commands, image: null));

        AssertSucceeded(run);
        Assert.Equal("false|1|0", workspace.Read(".qa-v/seen.txt"));
    }

    /// <summary>Atlas run 3514: Docker allocated another host port to the catcher's API when the catcher joined the stack's
    /// network, after "Prepare QA stack" had written the first one into .qa-e2e-env, and the browser tests got
    /// "Connection refused 127.0.0.1:32770". Docker's behaviour is modelled by the fake <c>docker</c> (measured on a real Linux
    /// dockerd 29.1.3): the stale port is refused, only the live one answers.</summary>
    [Fact]
    public async Task TheBrowserTests_GetTheLivePortOfTheCatcher_WhenDockerMovedItWhileTheStackWasBroughtUp()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        var environment = E2eEnvironment(
            "printf '%s' \"$QA_MAIL_API_URL\" > \"$QA_SOURCE/seen.txt\"; curl -fs -o /dev/null \"$QA_MAIL_API_URL/readyz\"", image: null);
        environment["FAKE_DOCKER_REBIND"] = "1";
        // Deploy V: the catcher leaves the networks, the stack comes up, the catcher joins them again.
        AssertSucceeded(await workspace.RunScriptAsync(
            "STACK=" + Stack + "\n" + Variable("APPLICATION_QA_MAIL_CATCHER") + "\nqa_mail_detach\nqa_mail_attach\n", environment));
        Assert.Equal("49155", workspace.Read("docker.port").Trim());

        var run = await workspace.RunAsync(E2e, environment);

        AssertSucceeded(run);
        Assert.Equal("http://127.0.0.1:49155", workspace.Read(".qa-v/seen.txt"));
        Assert.Equal("http://127.0.0.1:49155", workspace.EnvFile(".qa-e2e-env")["QA_MAIL_API_URL"]);
        Assert.Equal("qa-admin-42@qa.test", workspace.EnvFile(".qa-e2e-env")["QA_ADMIN_EMAIL"]);
    }

    [Fact]
    public async Task TheBrowserTests_AnUnansweringCatcher_FailTheStageBeforeTheCommandsRun_AndSayWhy()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        var environment = E2eEnvironment("true", "browser-image:test");
        environment["FAKE_CURL_FAILS"] = "1";

        var run = await workspace.RunAsync(E2e, environment);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains($"{Stack}-mailcatcher does not answer on http://127.0.0.1:49153", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("create --rm ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("QA_MAIL_API_URL")]
    [InlineData("QA_ADMIN_EMAIL")]
    [InlineData("QA_ADMIN_PASSWORD")]
    public async Task TheNamesOfTheConvention_AreReserved_ForTheProjectsOwnList(string name)
    {
        using var workspace = await WithPlaywrightSourceAsync();
        var environment = E2eEnvironment("true", "browser-image:test");
        environment["APPLICATION_QA_E2E_ENV"] = name;
        environment[name] = "from-the-project";

        var run = await workspace.RunAsync(E2e, environment);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains($"'{name}', which the platform reserves for itself", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("create --rm ", StringComparison.Ordinal));
    }

    /// <summary>Recette L11 (Astranya run 3973): the Compose file seeds role accounts from APP_EDITOR_PASSWORD, which no pipeline
    /// variable holds (no stored secret for a disposable stack): the stage drew a throwaway value for the stack, and the browser
    /// tests that sign in as that role get that same value, by name, never printed.</summary>
    [Fact]
    public async Task TheBrowserImage_ANameOnlyTheStackHolds_GetsTheStacksValue_ByNameAndNeverPrinted()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        workspace.Write(".qa-env", "DB_PASSWORD='Qa1-db'\nAPP_EDITOR_PASSWORD='Qa1-stack-editor-secret'\n");
        var environment = E2eEnvironment("true", "browser-image:test");
        environment["APPLICATION_QA_E2E_ENV"] = "APP_EDITOR_PASSWORD";
        environment["FAKE_DOCKER_ENV_PROBE"] = "APP_EDITOR_PASSWORD";

        var run = await workspace.RunAsync(E2e, environment);

        AssertSucceeded(run);
        var container = Assert.Single(workspace.DockerCalls, call => call.StartsWith("create --rm ", StringComparison.Ordinal));
        Assert.Contains(" --env APP_EDITOR_PASSWORD ", container, StringComparison.Ordinal);
        Assert.Equal("Qa1-stack-editor-secret", workspace.Read("docker.log.env"));
        Assert.DoesNotContain("Qa1-stack-editor-secret", container + run.Output + run.Errors, StringComparison.Ordinal);
        Assert.Contains("received (no pipeline variable of that name): APP_EDITOR_PASSWORD", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBrowserImage_APipelineVariable_StillWinsOverTheStacksValue()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        workspace.Write(".qa-env", "APP_EDITOR_PASSWORD='Qa1-stack-editor-secret'\n");
        var environment = E2eEnvironment("true", "browser-image:test");
        environment["APPLICATION_QA_E2E_ENV"] = "APP_EDITOR_PASSWORD";
        environment["APP_EDITOR_PASSWORD"] = "from-the-pipeline";
        environment["FAKE_DOCKER_ENV_PROBE"] = "APP_EDITOR_PASSWORD";

        var run = await workspace.RunAsync(E2e, environment);

        AssertSucceeded(run);
        Assert.Equal("from-the-pipeline", workspace.Read("docker.log.env"));
        Assert.DoesNotContain("no pipeline variable of that name", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBrowserImage_ANameNeitherThePipelineNorTheStackHolds_FailsTheStage()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        workspace.Write(".qa-env", "APP_EDITOR_PASSWORD='Qa1-stack-editor-secret'\n");
        var environment = E2eEnvironment("true", "browser-image:test");
        environment["APPLICATION_QA_E2E_ENV"] = "APP_EDITOR_PASSWORD, APP_UNKNOWN_PASSWORD";

        var run = await workspace.RunAsync(E2e, environment);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("APPLICATION_QA_E2E_ENV names 'APP_UNKNOWN_PASSWORD', but this pipeline has no variable of that name.", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("create --rm ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheBrowserTests_WithNoCatcherLeftByThePreparation_FailTheStage()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        workspace.Delete(".qa-e2e-env");

        var run = await workspace.RunAsync(E2e, E2eEnvironment("true", "browser-image:test"));

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(".qa-e2e-env", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("create --rm ", StringComparison.Ordinal));
    }

    /// <summary>Lot 26 (Atlas run 3575): on the host's network Chromium aborts every request with ERR_NETWORK_CHANGED whenever Docker
    /// changes an interface of the host. The browser container has its own network namespace, on the stack's networks, and the
    /// forwarder keeps the origins the tests receive: 127.0.0.1 on the ports of the front, the back and the mail API.</summary>
    [Fact]
    public async Task TheBrowserImage_RunsInItsOwnNetwork_NeverTheHostsAndForwardsTheThreeOriginsOfTheTests()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        workspace.Write(".qa-back-url", "http://127.0.0.1:23001");

        var run = await workspace.RunAsync(E2e, E2eEnvironment("true", "browser-image:test"));

        AssertSucceeded(run);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.Contains("--network host", StringComparison.Ordinal));
        var container = Assert.Single(workspace.DockerCalls, call => call.StartsWith("create --rm ", StringComparison.Ordinal));
        Assert.Contains(" --network net1 ", container, StringComparison.Ordinal);
        Assert.Contains("--label pipeline.role=qa-browser-tests", container, StringComparison.Ordinal);
        Assert.Contains("--init", container, StringComparison.Ordinal);
        Assert.Contains("--pids-limit 1024", container, StringComparison.Ordinal);
        Assert.Contains("--security-opt no-new-privileges", container, StringComparison.Ordinal);
        Assert.Contains("--user ", container, StringComparison.Ordinal);
        // The origins are the ones the tests get today, never rewritten.
        Assert.Contains("-e QA_FRONT_URL=http://127.0.0.1:23000 -e QA_BACK_URL=http://127.0.0.1:23001", container, StringComparison.Ordinal);
        // Forwarder first, one listener per origin: the container that publishes the host port, on its container port.
        Assert.Contains(
            $"perl /qa-forwarder.pl 23000=fakefront:8080 23001=fakeback:9090 49153={Stack}-mailcatcher:8025; true",
            container,
            StringComparison.Ordinal);
        Assert.Contains($"{Stack}-browser-tests", container, StringComparison.Ordinal);
        Assert.Contains($"start --attach {Stack}-browser-tests", workspace.DockerCalls);
        Assert.False(workspace.Exists(".qa-forwarder.pl"), "The forwarder file does not outlive the browser tests.");
        Assert.Contains("forwarding 127.0.0.1 to the stack: 23000=fakefront:8080", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBrowserImage_AStackPortNoContainerPublishes_FailsTheStageBeforeTheContainerExists()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        workspace.Write(".qa-back-url", "http://127.0.0.1:23999");

        var run = await workspace.RunAsync(E2e, E2eEnvironment("true", "browser-image:test"));

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("publishes the host port 23999 of http://127.0.0.1:23999", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("create ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheBrowserTests_ThatPass_KeepNoEvidenceAndPrintNoLog()
    {
        using var workspace = await WithPlaywrightSourceAsync();

        var run = await workspace.RunAsync(E2e, E2eEnvironment("true", "browser-image:test"));

        AssertSucceeded(run);
        Assert.DoesNotContain("evidence kept", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("logs ", StringComparison.Ordinal));
        Assert.False(workspace.Exists("qa-e2e-evidence"));
    }

    /// <summary>Lot 25: a failure keeps what explains it before the stack is destroyed, and still fails with the commands' status.</summary>
    [Fact]
    public async Task TheBrowserTests_ThatFail_KeepTheirFilesAndTheLogsOfTheStack_AndStillFailWithTheirStatus()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        workspace.Write(".qa-back-url", "http://127.0.0.1:23001");
        const string Commands = "mkdir -p \"$QA_SOURCE/.e2e-results\" \"$QA_SOURCE/test-results/a\" \"$QA_SOURCE/node_modules/x/test-results\"; "
            + "echo '<TestRun/>' > \"$QA_SOURCE/.e2e-results/r.trx\"; echo zip > \"$QA_SOURCE/test-results/a/trace.zip\"; "
            + "echo no > \"$QA_SOURCE/node_modules/x/test-results/n.txt\"; exit 3";

        var run = await workspace.RunAsync(E2e, E2eEnvironment(Commands, image: null));

        Assert.Equal(3, run.ExitCode);
        Assert.Contains(">>> The browser tests failed (status 3)", run.Output, StringComparison.Ordinal);
        Assert.Contains("./.e2e-results/r.trx (", run.Output, StringComparison.Ordinal);
        Assert.Contains("./test-results/a/trace.zip (4 bytes)", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("n.txt", run.Output, StringComparison.Ordinal);
        Assert.Equal("zip\n", workspace.Read("qa-e2e-evidence/test-results/a/trace.zip"));
        Assert.Contains(">>> docker logs --tail 300 fakefront (for http://127.0.0.1:23000)", run.Output, StringComparison.Ordinal);
        Assert.Contains(">>> docker logs --tail 300 fakeback (for http://127.0.0.1:23001)", run.Output, StringComparison.Ordinal);
        Assert.Contains($">>> docker logs --tail 300 {Stack}-mailcatcher (mail catcher)", run.Output, StringComparison.Ordinal);
        Assert.Contains("log line of fakefront", run.Output, StringComparison.Ordinal);
        Assert.Contains("logs --tail 300 fakefront", workspace.DockerCalls);
        Assert.Contains("logs --tail 300 fakeback", workspace.DockerCalls);
        Assert.Contains($"logs --tail 300 {Stack}-mailcatcher", workspace.DockerCalls);
        // Logs only: the containers' environment holds the stack's secrets and is never read.
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("inspect", StringComparison.Ordinal) || call.Contains(" inspect", StringComparison.Ordinal));
        Assert.DoesNotContain("Qa1-secret-value", run.Output + run.Errors, StringComparison.Ordinal);
    }

    /// <summary>PIPE-28: failed browser tests named by the .trx files are a result: published, the QA goes on. An aborted run is
    /// not, nor a code the runner never gives to failed tests (2 for Microsoft.Testing.Platform, 1 for VSTest).</summary>
    [Theory]
    [InlineData("<ResultSummary outcome=\"Failed\">", QaDefaultFailedTestRecapTests.MtpGlobalJson, 2, 0)]
    [InlineData("<ResultSummary outcome=\"Failed\">", QaDefaultFailedTestRecapTests.NoRunnerGlobalJson, 1, 0)]
    [InlineData("<ResultSummary outcome=\"Aborted\">", QaDefaultFailedTestRecapTests.MtpGlobalJson, 2, 2)]
    [InlineData("<ResultSummary outcome=\"Failed\">", QaDefaultFailedTestRecapTests.MtpGlobalJson, 7, 7)]
    [InlineData("<ResultSummary outcome=\"Failed\">", QaDefaultFailedTestRecapTests.NoRunnerGlobalJson, 137, 137)]
    public async Task PIPE28_FailedBrowserTests_AreAResult_UnlessTheirRunWasAborted(string summary, string globalJson, int code, int expected)
    {
        using var workspace = await WithPlaywrightSourceAsync();
        workspace.Write("zz-e2e.trx", "<TestRun>" + summary + "</ResultSummary><Results>"
            + "<UnitTestResult testName=\"Ats.Logo.Moves\" outcome=\"Failed\"></UnitTestResult>"
            + "<UnitTestResult testName=\"Ats.Logo.Shows\" outcome=\"Passed\"></UnitTestResult></Results></TestRun>");
        workspace.Write("zz-global.json", globalJson);
        var commands = "mkdir -p \"$QA_SOURCE/.e2e-results\"; cp zz-global.json \"$QA_SOURCE/global.json\"; "
            + $"cp zz-e2e.trx \"$QA_SOURCE/.e2e-results/e2e.trx\"; exit {code}";

        var run = await workspace.RunAsync(E2e, E2eEnvironment(commands, image: null));

        Assert.True(run.ExitCode == expected, run.Errors);
        Assert.Contains(">>> Browser test counters: 1 passed, 1 failed, 0 skipped.", run.Output, StringComparison.Ordinal);
        Assert.Equal(expected == 0, run.Output.Contains("##aetheus[setvariable name=QA_CURRENT_E2E_GATE_STATUS]1", StringComparison.Ordinal));
        Assert.Equal(expected == 0, workspace.Exists(".pipeline-test-results/failed-e2e-tests.trx"));
    }

    /// <summary>PIPE-28: a runner without .trx (Playwright for Node, Cypress) names its failed tests in a file.</summary>
    [Fact]
    public async Task PIPE28_FailedBrowserTests_NamedInTheProjectsOwnList_AreAResultToo()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        const string Commands = "mkdir -p \"$QA_SOURCE/.e2e-results\"; echo 'home shows' > \"$QA_SOURCE/.e2e-results/failed-tests.txt\"; exit 1";

        var run = await workspace.RunAsync(E2e, E2eEnvironment(Commands, image: null));

        AssertSucceeded(run);
        Assert.Contains("##aetheus[setvariable name=QA_CURRENT_E2E_GATE_STATUS]1", run.Output, StringComparison.Ordinal);
        Assert.Equal("home shows\n", workspace.Read(".pipeline-test-results/failed-e2e-tests.txt"));
    }

    /// <summary>PIPE-28: a killed process may leave the list of an unfinished run: no test result.</summary>
    [Fact]
    public async Task PIPE28_AProjectsOwnList_LeftByAKilledRun_IsNoResult()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        const string Commands = "mkdir -p \"$QA_SOURCE/.e2e-results\"; echo 'home shows' > \"$QA_SOURCE/.e2e-results/failed-tests.txt\"; exit 137";

        var run = await workspace.RunAsync(E2e, E2eEnvironment(Commands, image: null));

        Assert.Equal(137, run.ExitCode);
        Assert.DoesNotContain("QA_CURRENT_E2E_GATE_STATUS", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBrowserImage_ThatFails_KeepsTheEvidenceToo_WithTheContainersStatus()
    {
        using var workspace = await WithPlaywrightSourceAsync();
        var environment = E2eEnvironment("true", "browser-image:test");
        environment["FAKE_BROWSER_STATUS"] = "7";

        var run = await workspace.RunAsync(E2e, environment);

        Assert.Equal(7, run.ExitCode);
        Assert.Contains(">>> The browser tests failed (status 7)", run.Output, StringComparison.Ordinal);
        Assert.Contains("logs --tail 300 fakefront", workspace.DockerCalls);
        Assert.False(workspace.Exists(".qa-forwarder.pl"));
    }

    [Fact]
    public async Task TheShellOfTheBrowserTestsStep_AndItsHelpers_ParseOnAPosixShell_AndTheForwarderCompiles()
    {
        using var workspace = await QaWorkspace.CreateAsync();
        var environment = StepEnvironment();

        foreach (var (name, text) in new[]
        {
            (E2e, StepShell(E2e).Replace("$(QA_PORT)", "23000", StringComparison.Ordinal)),
            ("APPLICATION_QA_BROWSER_NET", Variable("APPLICATION_QA_BROWSER_NET")),
            ("APPLICATION_QA_E2E_EVIDENCE", Variable("APPLICATION_QA_E2E_EVIDENCE"))
        })
        {
            workspace.Write(".syntax.sh", text);
            var check = await workspace.RunScriptAsync("sh -n .syntax.sh", environment);
            Assert.True(check.ExitCode == 0, $"{name} does not parse: {check.Errors}");
        }

        workspace.Write("qa-forwarder.pl", Variable("APPLICATION_QA_BROWSER_FORWARDER"));
        var compile = await workspace.RunScriptAsync("perl -c qa-forwarder.pl", environment);
        Assert.True(compile.ExitCode == 0, $"The forwarder does not compile: {compile.Errors}");
    }

    [Fact]
    public async Task Teardown_RemovesTheCatcher_EvenWhenTheStackNeverGotDeployed_AndTheAdministratorFile()
    {
        using var workspace = await QaWorkspace.CreateAsync();
        workspace.Write(".qa-e2e-env", "QA_ADMIN_PASSWORD='x'\n");
        workspace.Write("docker.state", string.Empty);
        var environment = StepEnvironment();
        environment["QA_STACK_DEPLOYED"] = "false";

        var run = await workspace.RunAsync(Teardown, environment);

        AssertSucceeded(run);
        Assert.Contains("rm -f fakecatcherid", workspace.DockerCalls);
        Assert.False(workspace.Exists("docker.state"), "The catcher is gone.");
        Assert.False(workspace.Exists(".qa-e2e-env"));
    }

    [Fact]
    public async Task Teardown_ACatcherThatSurvivesItsRemoval_FailsTheStep()
    {
        using var workspace = await QaWorkspace.CreateAsync();
        workspace.Write("docker.state", string.Empty);
        var environment = StepEnvironment();
        environment["FAKE_DOCKER_KEEP"] = "1";

        var run = await workspace.RunAsync(Teardown, environment);

        // L12: the step fails, and its log says why and what is left before it does.
        Assert.Equal(1, run.ExitCode);
        var errors = ErrorLines(run.Errors);
        Assert.Equal($"ERROR The teardown of {Stack} failed: a mail catcher is still there after its removal.", errors[0]);
        Assert.Equal($"ERROR What is left of {Stack}:", errors[1]);
        Assert.Contains($"ERROR   mail catcher: {Stack}-mailcatcher (Up 2 minutes)", errors);
        Assert.DoesNotContain(">>> Mail catcher", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Teardown_AComposeDownThatFails_SaysSo_AndListsTheContainersVolumesAndNetworksLeft_ThenFails()
    {
        using var workspace = await QaWorkspace.CreateAsync();
        workspace.Write($".qa-v/{ComposeFile}", "services: {}\n");
        workspace.Write(".qa-env", "ENV='qa'\n");
        var environment = StepEnvironment();
        environment["QA_STACK_DEPLOYED"] = "true";
        environment["FAKE_COMPOSE_DOWN_ERR"] = "Error response from daemon: remove atlas-qa-rollback-42_pgdata: volume is in use";
        environment["FAKE_DOCKER_LEFT_CONTAINERS"] = $"{Stack}-back-1 (Exited (137) 4 seconds ago)\n{Stack}-db-1 (Up 3 minutes)";
        environment["FAKE_DOCKER_LEFT_VOLUMES"] = $"{Stack}_pgdata";

        var run = await workspace.RunAsync(Teardown, environment);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("volume is in use", run.Errors, StringComparison.Ordinal);
        Assert.Equal(
            [
                $"ERROR The teardown of {Stack} failed: docker compose down of {Stack} did not finish (its error is above).",
                $"ERROR What is left of {Stack}:",
                $"ERROR   container: {Stack}-back-1 (Exited (137) 4 seconds ago)",
                $"ERROR   container: {Stack}-db-1 (Up 3 minutes)",
                $"ERROR   volume: {Stack}_pgdata",
                "ERROR   network: net1"
            ],
            ErrorLines(run.Errors));
        Assert.DoesNotContain("destroyed", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Teardown_AVolumeThatSurvivesComposeDown_SaysSo_AndListsIt_ThenFails()
    {
        using var workspace = await QaWorkspace.CreateAsync();
        workspace.Write($".qa-v/{ComposeFile}", "services: {}\n");
        workspace.Write(".qa-env", "ENV='qa'\n");
        var environment = StepEnvironment();
        environment["QA_STACK_DEPLOYED"] = "true";
        environment["FAKE_DOCKER_LEFT_VOLUMES"] = $"{Stack}_pgdata";

        var run = await workspace.RunAsync(Teardown, environment);

        Assert.Equal(1, run.ExitCode);
        var errors = ErrorLines(run.Errors);
        Assert.Equal($"ERROR The teardown of {Stack} failed: volumes of {Stack} are still there after docker compose down.", errors[0]);
        Assert.Contains($"ERROR   volume: {Stack}_pgdata", errors);
        Assert.DoesNotContain(errors, line => line.StartsWith("ERROR   container:", StringComparison.Ordinal));
    }

    private static string[] ErrorLines(string errors) =>
        [.. errors.ReplaceLineEndings("\n").Split('\n').Where(line => line.StartsWith("ERROR ", StringComparison.Ordinal))];

    /// <summary>A scratch workspace: the files of a QA run, a <c>docker</c> that records its arguments, and a <c>curl</c> that
    /// answers like a ready catcher.</summary>
    private sealed class QaWorkspace : IDisposable
    {
        private const string FakeDocker = """
            #!/bin/sh
            printf '%s\n' "$*" >> "$FAKE_DOCKER_LOG"
            # What a Linux dockerd (29.1.3, measured) does to a dynamic host port (-p 127.0.0.1::8025) when the container joins
            # or leaves a network that sorts before "bridge": it allocates another one, and the old port is refused. Only when
            # FAKE_DOCKER_REBIND is set, so the other tests keep a fixed port.
            rebind() {
              test -n "${FAKE_DOCKER_REBIND:-}" || return 0
              PORT=49153; test ! -f "$FAKE_DOCKER_PORT" || PORT="$(cat "$FAKE_DOCKER_PORT")"
              echo $((PORT + 1)) > "$FAKE_DOCKER_PORT"
            }
            case "$1 $2" in
              "compose version") ;;
              "run -d") if test -n "${FAKE_DOCKER_RUN_FAILS:-}"; then echo "pull access denied" >&2; exit 1; fi; : > "$FAKE_DOCKER_STATE"; echo fakecatcherid ;;
              "ps --filter") echo fakefront; echo fakeback ;;
              "port "*)
                if test "$#" -eq 2; then
                  # `docker port <container>`: every published port of the container, as a real daemon prints them.
                  case "$2" in
                    fakefront) echo "8080/tcp -> 127.0.0.1:23000"; echo "8080/tcp -> [::]:23000" ;;
                    fakeback) echo "9090/tcp -> 127.0.0.1:23001" ;;
                  esac
                else
                  PORT=49153; test ! -f "$FAKE_DOCKER_PORT" || PORT="$(cat "$FAKE_DOCKER_PORT")"; echo "127.0.0.1:$PORT"
                fi ;;
              "create --rm")
                # What `--env NAME` would hand the container: the value of NAME in docker's own environment (FAKE_DOCKER_ENV_PROBE).
                if test -n "${FAKE_DOCKER_ENV_PROBE:-}"; then eval "printf '%s' \"\${$FAKE_DOCKER_ENV_PROBE-unset}\"" > "$FAKE_DOCKER_LOG.env"; fi
                echo fakebrowserid ;;
              "start --attach") exit "${FAKE_BROWSER_STATUS:-0}" ;;
              "logs --tail") echo "log line of $4" ;;
              "ps -aq") if test -e "$FAKE_DOCKER_STATE"; then echo fakecatcherid; fi ;;
              # The teardown's list of what is left: the catcher while it exists, the stack's containers and volumes as the
              # test sets them (FAKE_DOCKER_LEFT_CONTAINERS, FAKE_DOCKER_LEFT_VOLUMES), one per line.
              "ps -a")
                case "$*" in
                  *qa.mail-catcher=*) if test -e "$FAKE_DOCKER_STATE"; then echo "$QA_STACK-mailcatcher (Up 2 minutes)"; fi ;;
                  *com.docker.compose.project=*) test -z "${FAKE_DOCKER_LEFT_CONTAINERS:-}" || printf '%s\n' "$FAKE_DOCKER_LEFT_CONTAINERS" ;;
                esac ;;
              "volume ls") test -z "${FAKE_DOCKER_LEFT_VOLUMES:-}" || printf '%s\n' "$FAKE_DOCKER_LEFT_VOLUMES" ;;
              "compose -p") case "$*" in *" down "*) if test -n "${FAKE_COMPOSE_DOWN_ERR:-}"; then echo "$FAKE_COMPOSE_DOWN_ERR" >&2; exit 1; fi ;; esac ;;
              "rm -f") if test -z "${FAKE_DOCKER_KEEP:-}"; then rm -f "$FAKE_DOCKER_STATE"; fi ;;
              "network ls") echo net1 ;;
              "network connect") if test -n "${FAKE_NET_CONNECT_ERR:-}"; then echo "$FAKE_NET_CONNECT_ERR" >&2; exit 1; fi; rebind ;;
              "network disconnect") if test -n "${FAKE_NET_DISCONNECT_ERR:-}"; then echo "$FAKE_NET_DISCONNECT_ERR" >&2; exit 1; fi; rebind ;;
            esac
            exit 0
            """;

        private const string FakeCurl = """
            #!/bin/sh
            for URL; do :; done
            PORT="${URL#http://127.0.0.1:}"; PORT="${PORT%%/*}"
            CURRENT=49153; test ! -f "$FAKE_DOCKER_PORT" || CURRENT="$(cat "$FAKE_DOCKER_PORT")"
            test "$PORT" = "$CURRENT" || { echo "curl: (7) Failed to connect to 127.0.0.1 port $PORT: Connection refused" >&2; exit 7; }
            test -z "${FAKE_CURL_FAILS:-}"
            """;

        private QaWorkspace() => Root = Directory.CreateTempSubdirectory("qa-mail-").FullName;

        private string Root { get; }

        private string Bin => Path.Combine(Root, "fakebin");

        public IReadOnlyList<string> DockerCalls =>
            File.Exists(Path.Combine(Root, "docker.log"))
                ? [.. File.ReadAllText(Path.Combine(Root, "docker.log")).ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)]
                : [];

        public static async Task<QaWorkspace> CreateAsync()
        {
            var workspace = new QaWorkspace();
            Directory.CreateDirectory(workspace.Bin);
            await workspace.WriteExecutableAsync("docker", FakeDocker);
            // Like the real catcher: it answers on the port Docker publishes now, and refuses every other (a stale one).
            await workspace.WriteExecutableAsync("curl", FakeCurl);
            await workspace.WriteExecutableAsync("sleep", "#!/bin/sh\nexit 0\n");
            return workspace;
        }

        /// <summary>A workspace holding the sealed source of an application whose Compose file is <paramref name="compose"/>.</summary>
        public static async Task<QaWorkspace> WithSealedSourceAsync(string compose)
        {
            var workspace = await CreateAsync();
            Directory.CreateDirectory(Path.Combine(workspace.Root, ".pipeline-artifacts"));
            await using (var file = File.Create(Path.Combine(workspace.Root, ".pipeline-artifacts", "source.tar.gz")))
            await using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            await using (var tar = new TarWriter(gzip, leaveOpen: false))
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, ComposeFile)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(compose.ReplaceLineEndings("\n") + "\n"))
                };
                await tar.WriteEntryAsync(entry, TestContext.Current.CancellationToken);
            }

            workspace.Write(".pipeline-artifacts/source-commit", "0123456789abcdef");
            return workspace;
        }

        public void Write(string relative, string content)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content.ReplaceLineEndings("\n"), new UTF8Encoding(false));
        }

        public string Read(string relative) => File.ReadAllText(Path.Combine(Root, relative)).ReplaceLineEndings("\n");

        public bool Exists(string relative) => File.Exists(Path.Combine(Root, relative));

        public void Delete(string relative) => File.Delete(Path.Combine(Root, relative));

        /// <summary>A <c>NAME='value'</c> environment file, as <c>docker compose --env-file</c> reads it.</summary>
        public Dictionary<string, string> EnvFile(string relative) => Read(relative)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Regex.Match(line, @"^([A-Za-z_][A-Za-z0-9_]*)='(.*)'$"))
            .Where(match => match.Success)
            .ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value, StringComparer.Ordinal);

        public Task<(int ExitCode, string Output, string Errors)> RunAsync(string stepName, Dictionary<string, string> environment) =>
            RunScriptAsync(
                // The engine replaces its own $(NAME) macros before the shell sees the text: the run's first port.
                StepShell(stepName).Replace("$(QA_PORT)", "23000", StringComparison.Ordinal),
                environment);

        public async Task<(int ExitCode, string Output, string Errors)> RunScriptAsync(string script, Dictionary<string, string> environment)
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
            startInfo.Environment["WORKSPACE"] = ToShellPath(Root);
            startInfo.Environment["FAKE_DOCKER_LOG"] = ToShellPath(Path.Combine(Root, "docker.log"));
            startInfo.Environment["FAKE_DOCKER_STATE"] = ToShellPath(Path.Combine(Root, "docker.state"));
            startInfo.Environment["FAKE_DOCKER_PORT"] = ToShellPath(Path.Combine(Root, "docker.port"));
            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await output, await errors);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);

        private async Task WriteExecutableAsync(string name, string content)
        {
            var path = Path.Combine(Bin, name);
            await File.WriteAllTextAsync(path, content.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), TestContext.Current.CancellationToken);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        private static string ToShellPath(string path) =>
            OperatingSystem.IsWindows()
                ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
                : path;
    }
}
