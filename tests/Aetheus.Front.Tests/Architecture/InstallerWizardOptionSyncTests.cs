// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Architecture;

/// <summary>
/// D23-5 (user decision 2026-12-23): an option added to the Linux agent installer appears, in the same change, where
/// the user chooses it, the Add-Agent wizard. Every <c>--enable-*</c> flag of the installer's argument parser has to be
/// granted by the command the wizard shows once every card is ticked (by the flag itself, by another emitted flag that
/// turns on the same switches, or by an emitted <c>--module</c>), or be listed in <see cref="NotOffered"/> with its
/// reason. The wizard is driven by clicking its cards, and with every card unticked it must emit no option at all, so
/// an option emitted by a default value that no card controls fails here too.
/// </summary>
public sealed class InstallerWizardOptionSyncTests : BunitContext
{
    private const string DummyFlag = "--enable-zz-dummy";

    /// <summary>Installer flags the wizard deliberately does not offer, each with its reason. Empty today.</summary>
    private static readonly Dictionary<string, string> NotOffered = new(StringComparer.Ordinal);

    public InstallerWizardOptionSyncTests()
    {
        var handler = BunitTestHelper.RegisterServices(this);
        handler.SetJsonResponse(HttpMethod.Get, "api/servers/agent-server-url", new { Url = "https://localhost:5301" });
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ApiBaseUrl"] = "https://localhost:5301" })
            .Build());
    }

    [Fact]
    public async Task EveryInstallerEnableFlag_IsGrantedByTheWizard_OrListedWithItsReason()
    {
        var script = InstallerScript();
        var command = await CommandAsync(ticked: true);
        var declared = EnableArms(script);

        // The parser was really read: an empty or partial extraction would pass for nothing.
        var unread = UnreadLines(script);
        Assert.True(unread.Count == 0,
            "Installer parser lines naming an --enable-* option this guard cannot read (write a plain arm, or teach EnableArms the form): "
            + string.Join(" / ", unread));
        Assert.True(declared.Count >= 18, $"Only {declared.Count} --enable-* flags read from the installer.");
        Assert.All(EnableFlags(command), flag => Assert.Contains(flag, declared.Keys));
        var missing = NotGranted(script, command).Where(flag => !NotOffered.ContainsKey(flag)).ToList();
        Assert.True(missing.Count == 0,
            "Installer options the Add-Agent wizard does not offer (add a card, or list the flag with its reason): "
            + string.Join(", ", missing));
        Assert.All(NotOffered, entry =>
        {
            Assert.Contains(entry.Key, NotGranted(script, command));
            Assert.False(string.IsNullOrWhiteSpace(entry.Value), $"{entry.Key} is listed without a reason.");
        });
    }

    [Fact]
    public async Task WithEveryCardUnticked_TheWizardEmitsNoInstallerOption()
    {
        var command = await CommandAsync(ticked: false);

        Assert.Empty(EnableFlags(command));
        Assert.DoesNotContain("--module", command, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInstallerFlagNoCardLeadsTo_IsNamed()
    {
        var withDummy = WithArm($"{DummyFlag}) ENABLE_ZZ_DUMMY=1; mark_explicit ZZ_DUMMY; shift ;;");

        Assert.Empty(UnreadLines(withDummy));
        Assert.Equal([DummyFlag], NotGranted(withDummy, await CommandAsync(ticked: true)));
    }

    [Theory]
    [InlineData("--enable-zz-dummy=*) ENABLE_ZZ_DUMMY=1; shift ;;")]
    [InlineData("\"--enable-zz-dummy\") ENABLE_ZZ_DUMMY=1; shift ;;")]
    [InlineData("--enable-zz-dummy | --enable-zz-other) ENABLE_ZZ_DUMMY=1; shift ;;")]
    [InlineData("--enable-docker=*) ENABLE_ZZ_DUMMY=1; shift ;;")] // Its flag is read from another arm, this line is not.
    [InlineData("--yy) shift ;; --enable-zz-dummy) ENABLE_ZZ_DUMMY=1; shift ;;")]
    public void AnArmWrittenInAFormTheGuardCannotRead_IsNamed(string arm) =>
        Assert.Equal([arm], UnreadLines(WithArm(arm)));

    /// <summary>The installer with one more arm in its parser, in memory only: the file on disk is never written.</summary>
    private static string WithArm(string arm)
    {
        const string anchor = "        --enable-host-reboot)";
        var script = InstallerScript();
        Assert.Contains(anchor, script, StringComparison.Ordinal);
        return script.Replace(anchor, $"        {arm}\n{anchor}", StringComparison.Ordinal);
    }

    /// <summary>The Linux install command once the user has ticked, or unticked, every card of the wizard.</summary>
    private async Task<string> CommandAsync(bool ticked)
    {
        var cut = Render<AddAgent>();
        await cut.Find("button.lyra-wizard__next").ClickAsync(new MouseEventArgs());
        var count = cut.FindAll(".lyra-selectable-card").Count;
        for (var index = 0; index < count; index++)
        {
            var card = cut.FindAll(".lyra-selectable-card")[index];
            if (card.ClassList.Contains("lyra-selectable-card--selected") != ticked)
                await card.ClickAsync(new MouseEventArgs());
        }

        Assert.All(cut.FindAll(".lyra-selectable-card"),
            card => Assert.Equal(ticked, card.ClassList.Contains("lyra-selectable-card--selected")));
        return cut.Instance.GetAllCommands().Single(line => line.Contains("install-agent-linux.sh", StringComparison.Ordinal));
    }

    private static string InstallerScript() => File
        .ReadAllText(Path.Combine(RepositoryScan.Root, "deploy", "agent-installer", "install-agent-linux.sh"))
        .ReplaceLineEndings("\n");

    private static IEnumerable<string> EnableFlags(string command) =>
        Regex.Matches(command, "--enable-[a-z0-9-]+").Select(match => match.Value);

    /// <summary>The <c>--enable-*</c> arms of the argument parser, each with the <c>ENABLE_*</c> switches it turns on.</summary>
    private static Dictionary<string, IReadOnlyList<string>> EnableArms(string script)
    {
        return Regex.Matches(Parser(script), @"^[ \t]*([a-z0-9|-]+)\)(.*?);;", RegexOptions.Multiline | RegexOptions.Singleline)
            .SelectMany(arm => arm.Groups[1].Value.Split('|')
                .Where(flag => flag.StartsWith("--enable-", StringComparison.Ordinal))
                .Select(flag => (Flag: flag, Switches: TurnedOn(arm.Groups[2].Value))))
            .ToDictionary(arm => arm.Flag, arm => arm.Switches, StringComparer.Ordinal);
    }

    /// <summary>The installer's argument parser, its <c>while</c> loop.</summary>
    private static string Parser(string script) => Regex.Match(script, """^while \[ "\$#" -gt 0 \]; do\n(.*?)^done$""",
        RegexOptions.Multiline | RegexOptions.Singleline).Groups[1].Value;

    /// <summary>The parser lines, comments aside, that carry <c>--enable-</c> anywhere <see cref="EnableArms"/> does not
    /// read it: every occurrence has to stand in the plain label that opens the line, and that label's flags be extracted.</summary>
    private static List<string> UnreadLines(string script)
    {
        var arms = EnableArms(script);
        return [.. Parser(script).Split('\n').Select(line => line.Trim())
            .Where(line => !line.StartsWith('#') && line.Contains("--enable-", StringComparison.Ordinal))
            .Where(line =>
            {
                var read = Regex.Match(line, @"^([a-z0-9|-]+)\)").Groups[1].Value.Split('|').Count(arms.ContainsKey);
                return read != Regex.Count(line, "--enable-");
            })];
    }

    private static IReadOnlyList<string> TurnedOn(string shell) =>
        [.. Regex.Matches(shell, @"\b(ENABLE_[A-Z0-9_]+)=1\b").Select(match => match.Groups[1].Value)];

    /// <summary>The installer flags whose switches the command does not all turn on. A flag turning on no switch is one
    /// too: this guard cannot tell what it gives.</summary>
    private static List<string> NotGranted(string script, string command)
    {
        var arms = EnableArms(script);
        var granted = EnableFlags(command).Where(arms.ContainsKey).SelectMany(flag => arms[flag]).ToHashSet(StringComparer.Ordinal);
        foreach (Match module in Regex.Matches(command, "--module ([a-z-]+)"))
        {
            // The installer expands a module in its own block: if [ "$MODULE_<NAME>" -eq 1 ]; then ... fi
            var name = module.Groups[1].Value.Replace('-', '_').ToUpperInvariant();
            var block = Regex.Match(script, $"""^if \[ "\$MODULE_{name}" -eq 1 \]; then\n(.*?)^fi$""",
                RegexOptions.Multiline | RegexOptions.Singleline);
            Assert.True(block.Success, $"The installer has no expansion block for --module {module.Groups[1].Value}.");
            granted.UnionWith(TurnedOn(block.Groups[1].Value));
        }

        return [.. arms.Where(arm => arm.Value.Count == 0 || !arm.Value.All(granted.Contains)).Select(arm => arm.Key)];
    }
}
