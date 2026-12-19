// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using System.Text.Json;
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// A server installed before the generic virtual hosts forwarded the WebSocket upgrade has neither mod_proxy_wstunnel
/// nor, sometimes, mod_rewrite: the <c>apache-config</c> step enables the modules its set names before it writes the
/// set, through the root-owned module helper, and stops with the previous set untouched when one cannot be enabled.
/// Real files in temporary sites and mods directories; the helper and configtest answer from the test.
/// </summary>
public sealed class ApacheConfigSetModuleTests : IDisposable
{
    private const string Site = "api.example.test-ssl.conf";
    private readonly string _root = Directory.CreateTempSubdirectory("aetheus-apache-modules-").FullName;
    private readonly OutputLog _log = new();
    private readonly List<string> _calls = [];

    public ApacheConfigSetModuleTests()
    {
        Directory.CreateDirectory(Available);
        Directory.CreateDirectory(Enabled);
        Directory.CreateDirectory(Mods);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Available => Path.Combine(_root, "sites-available");
    private string Enabled => Path.Combine(_root, "sites-enabled");
    private string Mods => Path.Combine(_root, "mods-enabled");

    /// <summary>The generic API virtual host a new project receives, as the repository versions it.</summary>
    private static string GenericApiVhost() =>
        File.ReadAllText(Path.Combine(RepositoryScan.Root, "deploy", "config-templates", "apache", "api-https.conf"));

    [Fact]
    public void TheGenericVirtualHost_NeedsRewriteWebSocketTunnelAndSetEnvIf()
    {
        Assert.Equal(
            ["rewrite", "proxy_wstunnel", "setenvif"],
            ApacheRequiredModules.For([Encoding.UTF8.GetBytes(GenericApiVhost())]));
    }

    [Fact]
    public void ACommentedDirective_NeedsNoModule()
    {
        Assert.Empty(ApacheRequiredModules.For([Encoding.UTF8.GetBytes(
            "<VirtualHost *:443>\n    # RewriteRule ^/?(.*) ws://127.0.0.1:5000/$1 [P,L]\n    ProxyPass / http://127.0.0.1:5000/\n</VirtualHost>\n")]));
    }

    [Fact]
    public async Task AnOldServer_GetsTheMissingModulesEnabled_BeforeTheSetIsWrittenAndTested()
    {
        await File.WriteAllTextAsync(Path.Combine(Mods, "rewrite.load"), "LoadModule rewrite_module", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(Mods, "setenvif.load"), "LoadModule setenvif_module", TestContext.Current.CancellationToken);

        var result = await Applier(_ => 0).ApplyAsync(Payload(GenericApiVhost()), 30, _log.Write, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        // Only the module that was missing, and before the configuration test of the new set.
        Assert.Equal(["enable proxy_wstunnel", "ApacheTestConfig", "ApacheReload"], _calls);
        Assert.True(File.Exists(Path.Combine(Available, Site)));
        Assert.True(_log.Has("needs the Apache module proxy_wstunnel, which is not enabled: enabling it.", TaskLogLevel.Info));
    }

    [Fact]
    public async Task AModuleThatCannotBeEnabled_StopsTheStep_AndWritesNothing()
    {
        await File.WriteAllTextAsync(Path.Combine(Available, Site), "previous vhost", TestContext.Current.CancellationToken);

        var result = await Applier(module => module == "proxy_wstunnel" ? 1 : 0)
            .ApplyAsync(Payload(GenericApiVhost()), 30, _log.Write, TestContext.Current.CancellationToken);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(["enable rewrite", "enable proxy_wstunnel"], _calls);
        Assert.Equal("previous vhost", await File.ReadAllTextAsync(Path.Combine(Available, Site), TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(Enabled, Site)));
        Assert.True(_log.Has(
            "The Apache module proxy_wstunnel could not be enabled; the configuration set was not applied.", TaskLogLevel.Error));
    }

    [Fact]
    public async Task TheExecutor_EnablesAModule_ThroughTheRootOwnedHelper_WithTheNameOnStandardInput()
    {
        var helperCalls = new List<(IReadOnlyList<string> Argv, string Input)>();
        var executor = new ApacheOperationExecutor(Options.Create(new AetheusAgentOptions()), NullLogger<ApacheOperationExecutor>.Instance)
        {
            IsLinux = true,
            SitesAvailablePath = Available,
            SitesEnabledPath = Enabled,
            ModsEnabledPath = Mods,
            CreateSiteSymbolicLink = CreateLink,
            PrivilegedOperationRunner = (_, _, _, _) => Task.FromResult(new ExecutorResult(0, false)),
            RunModuleHelperAsync = (argv, input, _, _, _) =>
            {
                helperCalls.Add((argv, input));
                return Task.FromResult(new ExecutorResult(0, false));
            }
        };

        var result = await executor.ExecuteAsync(
            OperationKind.ApacheApplyConfigSet, "config-set", Payload(GenericApiVhost()), 30, _log.Write,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["rewrite\n", "proxy_wstunnel\n", "setenvif\n"], helperCalls.Select(call => call.Input));
        Assert.All(helperCalls, call => Assert.Equal(["-n", ApacheOperationExecutor.ModuleHelperPath, "enable"], call.Argv));
    }

    // The helper answers the exit code the test gives for the module; configtest and reload succeed.
    private ApacheConfigSetApplier Applier(Func<string, int> moduleExitCode) => new(
        Available, Enabled, CreateLink,
        (kind, _, _, _) =>
        {
            _calls.Add(kind.ToString());
            return Task.FromResult(new ExecutorResult(0, false));
        },
        platformOverride: true,
        Mods,
        (module, _, _, _) =>
        {
            _calls.Add("enable " + module);
            return Task.FromResult(new ExecutorResult(moduleExitCode(module), false));
        },
        ApacheConfigSetPreflights.OwnedByTheAgent(Available, Enabled));

    private static FileSystemInfo CreateLink(string link, string target)
    {
        File.WriteAllText(link, "-> " + target);
        return new FileInfo(link);
    }

    private static Dictionary<string, string> Payload(string vhost)
    {
        var manifest = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [Site] = Convert.ToBase64String(Encoding.UTF8.GetBytes(vhost)),
        });
        return new Dictionary<string, string>
        {
            ["AETHEUS_APACHE_CONFIG_SET_B64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest)),
        };
    }
}
