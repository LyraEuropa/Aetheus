// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using System.Text.Json;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Operations;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// P8c: what the configuration-set step checks before it writes anything, and what it says when a write fails before
/// anything changed. A site Apache would hide behind another file, a file the agent may not replace, and a file whose
/// HTTPS virtual host the set would drop are refused with the host untouched; a write that fails before the first
/// change reports its own cause, not a restore. Real files in temporary sites-available and sites-enabled directories;
/// the site link is a file naming its target, and configtest and reload answer from a script.
/// </summary>
public sealed class ApacheConfigSetPreflightTests : IDisposable
{
    private const string Site = "shop.conf";
    private const string Agent = "aetheus";
    private const string Http = "<VirtualHost *:80>\n    ServerName shop.example.test\n</VirtualHost>\n";
    private const string Https = "<VirtualHost *:443>\n    ServerName shop.example.test\n</VirtualHost>\n";
    private readonly string _root = Directory.CreateTempSubdirectory("aetheus-apache-preflight-").FullName;
    private readonly OutputLog _log = new();
    private readonly List<OperationKind> _operations = [];
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);

    public ApacheConfigSetPreflightTests()
    {
        Directory.CreateDirectory(Available);
        Directory.CreateDirectory(Enabled);
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private string Available => Path.Combine(_root, "sites-available");
    private string Enabled => Path.Combine(_root, "sites-enabled");

    [Fact]
    public async Task AnotherEnabledSite_ThatDeclaresTheSameServerNameOnTheSamePort_IsRefusedBeforeAnythingIsWritten()
    {
        await Write(Enabled, "000-handmade.conf", Http);

        var result = await Apply((Site, Http));

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(File.Exists(Path.Combine(Available, Site)));
        Assert.False(File.Exists(Path.Combine(Enabled, Site)));
        Assert.Empty(_operations);
        Assert.True(_log.Has(
            "The enabled site 000-handmade.conf already declares ServerName shop.example.test on port 80", TaskLogLevel.Error));
        Assert.True(_log.Has("APACHE_SITE_NAME", TaskLogLevel.Error));
    }

    [Fact]
    public async Task AnotherEnabledSite_ThatSortsAfterTheSetsFile_IsTakenOver_WithAWarningNamingIt()
    {
        // A project moving off a hand-written site (APACHE_SITE_NAME sorting before the old file) must deploy while the
        // old file is still enabled: the set's file answers first, and the step says the old one is now ignored.
        await Write(Enabled, "zzz-handmade.conf", Http);

        var result = await Apply((Site, Http));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Http, await File.ReadAllTextAsync(Path.Combine(Available, Site), TestContext.Current.CancellationToken));
        Assert.True(_log.Has(
            $"{Site} of this configuration set sorts before the enabled site zzz-handmade.conf", TaskLogLevel.Warning));
        Assert.DoesNotContain(_log.Lines, line => line.Level == TaskLogLevel.Error);
    }

    [Fact]
    public async Task AnotherEnabledSite_ThatDeclaresTheSameNameOnAnotherPort_DoesNotStopTheSet()
    {
        await Write(Enabled, "shop-ssl.conf", Https);

        var result = await Apply((Site, Http));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Http, await File.ReadAllTextAsync(Path.Combine(Available, Site), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AFileThatHoldsTheHttpsVirtualHost_IsNotReplacedByAnHttpOnlyFile()
    {
        await Write(Available, Site, Http + Https);
        await Write(Enabled, Site, Http + Https);

        var result = await Apply((Site, Http));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(Http + Https, await File.ReadAllTextAsync(Path.Combine(Available, Site), TestContext.Current.CancellationToken));
        Assert.Empty(_operations);
        Assert.True(_log.Has(
            $"{Path.Combine(Available, Site)} also serves shop.example.test on port 443", TaskLogLevel.Error));
    }

    [Fact]
    public async Task AnHttpsFileThatAlsoHeldTheHttpVirtualHost_IsReplaced_WhenAnotherEnabledFileServesPort80()
    {
        await Write(Available, "shop-ssl.conf", Http + Https);
        await Write(Enabled, Site, Http);

        var result = await Apply(("shop-ssl.conf", Https));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Https, await File.ReadAllTextAsync(Path.Combine(Available, "shop-ssl.conf"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AWriteThatFailsBeforeAnyChange_ReportsItsCause_AndNeitherRestoresNorAsksForAnOperator()
    {
        // The sites-available entry cannot be replaced (here a directory, on a host a root-owned entry of the sticky
        // directory), and the sites-enabled entry cannot be removed either: nothing of the host may change.
        Directory.CreateDirectory(Path.Combine(Available, Site));
        await Write(Enabled, Site, "previous enabled copy");
        File.SetAttributes(Path.Combine(Enabled, Site), FileAttributes.ReadOnly);

        var result = await Apply((Site, Http));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Empty(_operations);
        Assert.Equal("previous enabled copy", await File.ReadAllTextAsync(Path.Combine(Enabled, Site), TestContext.Current.CancellationToken));
        Assert.True(_log.Has("Apache configuration apply failed before anything was changed", TaskLogLevel.Error));
        Assert.DoesNotContain(_log.Lines, line => line.Message.Contains("anual intervention", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Lines, line => line.Message.Contains("Restoring", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASiteEntryAnotherAccountOwns_IsRefusedBeforeAnythingIsWritten(bool theFileItself)
    {
        await Write(Available, Site, Http);
        await Write(Enabled, Site, "-> " + Path.Combine(Available, Site));
        var foreign = Path.Combine(theFileItself ? Available : Enabled, Site);
        _owners[foreign] = "root";

        var result = await Apply((Site, Http.Replace("</VirtualHost>", "    ServerAlias www.shop.example.test" + "\n</VirtualHost>", StringComparison.Ordinal)));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(Http, await File.ReadAllTextAsync(Path.Combine(Available, Site), TestContext.Current.CancellationToken));
        Assert.Empty(_operations);
        Assert.True(_log.Has($"{foreign} belongs to root, not to the agent's account {Agent}", TaskLogLevel.Error));
        Assert.True(_log.Has("APACHE_SITE_NAME", TaskLogLevel.Error));
    }

    [Fact]
    public async Task ASiteEntryWhoseOwnerCannotBeRead_IsRefused()
    {
        await Write(Available, Site, Http);
        _owners[Path.Combine(Available, Site)] = "?";

        var result = await Apply((Site, Http));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Empty(_operations);
        Assert.True(_log.Has($"The owner of {Path.Combine(Available, Site)} could not be read", TaskLogLevel.Error));
    }

    private static Task Write(string directory, string name, string content) =>
        File.WriteAllTextAsync(Path.Combine(directory, name), content, TestContext.Current.CancellationToken);

    private Task<ExecutorResult> Apply(params (string Name, string Content)[] files)
    {
        var applier = new ApacheConfigSetApplier(
            Available, Enabled, CreateLink,
            (kind, _, _, _) =>
            {
                _operations.Add(kind);
                return Task.FromResult(new ExecutorResult(0, false));
            },
            platformOverride: true, Path.Combine(_root, "mods-enabled"),
            (module, _, _, _) => throw new InvalidOperationException($"The sets of these tests need no module, not {module}."),
            new ApacheConfigSetPreflight(Available, Enabled, ReadOwners, Agent));
        return applier.ApplyAsync(Payload(files), 30, _log.Write, TestContext.Current.CancellationToken);
    }

    // The owner the test gave a path, the agent's for every other one; "?" stands for an owner stat could not read.
    private Task<IReadOnlyDictionary<string, string>> ReadOwners(IReadOnlyList<string> paths, CancellationToken _) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(paths
            .Select(path => (Path: path, Owner: _owners.GetValueOrDefault(path, Agent)))
            .Where(entry => entry.Owner != "?")
            .ToDictionary(entry => entry.Path, entry => entry.Owner, StringComparer.Ordinal));

    private static FileSystemInfo CreateLink(string link, string target)
    {
        File.WriteAllText(link, "-> " + target);
        return new FileInfo(link);
    }

    private static Dictionary<string, string> Payload((string Name, string Content)[] files)
    {
        var manifest = JsonSerializer.Serialize(files.ToDictionary(
            file => file.Name, file => Convert.ToBase64String(Encoding.UTF8.GetBytes(file.Content))));
        return new Dictionary<string, string>
        {
            ["AETHEUS_APACHE_CONFIG_SET_B64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest)),
        };
    }
}

/// <summary>The configuration-set preflight of the tests whose host has no owners: every site entry is the agent's.</summary>
internal static class ApacheConfigSetPreflights
{
    internal const string AgentUser = "aetheus";

    internal static Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyDictionary<string, string>>> EveryPathOwnedBy(string owner) =>
        (paths, _) => Task.FromResult<IReadOnlyDictionary<string, string>>(
            paths.Distinct(StringComparer.Ordinal).ToDictionary(path => path, _ => owner, StringComparer.Ordinal));

    internal static ApacheConfigSetPreflight OwnedByTheAgent(string sitesAvailable, string sitesEnabled) =>
        new(sitesAvailable, sitesEnabled, EveryPathOwnedBy(AgentUser), AgentUser);
}
