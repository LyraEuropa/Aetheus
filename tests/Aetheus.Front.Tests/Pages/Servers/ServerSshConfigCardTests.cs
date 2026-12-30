// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Resources;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using NSubstitute;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>PLAN-010 lot 1: the SSH card says what is known, and says "unknown" with its reason
/// for what the agent could not read, never a reassuring value.</summary>
public sealed class ServerSshConfigCardTests : BunitContext
{
    public ServerSshConfigCardTests() => BunitTestHelper.RegisterServices(this);

    private static SshConfigStatusDto Status(SshConfigDataDto snapshot, params SshConfigChangeDto[] changes) => new()
    {
        Snapshot = snapshot,
        BaselineAt = new DateTime(2026, 10, 17, 8, 0, 0, DateTimeKind.Local),
        ObservedAt = new DateTime(2026, 10, 17, 9, 0, 0, DateTimeKind.Local),
        RecentChanges = [.. changes]
    };

    [Fact]
    public void NoSnapshot_SaysNotCollected()
    {
        var cut = Render<ServerSshConfigCard>(p => p.Add(x => x.Status, null));

        Assert.Contains("SshNotCollected", cut.Markup, StringComparison.Ordinal);
        Assert.NotNull(cut.Find(".ssh-not-collected"));
        Assert.Empty(cut.FindAll(".ssh-setting-permitrootlogin"));
    }

    [Fact]
    public void KnownValues_ShowValueAndTheLineThatSetIt()
    {
        var cut = Render<ServerSshConfigCard>(p => p.Add(x => x.Status, Status(new SshConfigDataDto
        {
            Collected = true,
            PermitRootLogin = new SshSettingDto { Value = "yes", Source = "/etc/ssh/sshd_config.d/10-open.conf:1" },
            PasswordAuthentication = new SshSettingDto { Value = "no", Source = "default", OverriddenInMatch = true },
            AuthorizedKeysFile = new SshSettingDto { Value = ".ssh/authorized_keys", Source = "default" }
        })));

        var root = cut.Find(".ssh-setting-permitrootlogin");
        Assert.Contains("yes", root.TextContent, StringComparison.Ordinal);
        Assert.Contains("/etc/ssh/sshd_config.d/10-open.conf:1", root.TextContent, StringComparison.Ordinal);
        var password = cut.Find(".ssh-setting-passwordauthentication").TextContent;
        Assert.Contains("SshDefaultSource", password, StringComparison.Ordinal);
        Assert.Contains("SshAlsoInMatch", password, StringComparison.Ordinal);
        Assert.Equal(LyraTone.Danger, ServerSshConfigCard.RootLoginTone("yes"));
    }

    // R15-6: what the agent cannot read is said ONCE, with its remedy, never beside every unknown value.
    [Fact]
    public void R15_6_UnreadableIncludeAndRootKeys_AreSaidOnce_WithTheRemedy()
    {
        Services.GetRequiredService<IStringLocalizer<AppStrings>>()["SshUnknownSettingsNotice"]
            .Returns(new LocalizedString("SshUnknownSettingsNotice", "Cannot read {0}: update the agent"));
        Services.GetRequiredService<IStringLocalizer<AppStrings>>()["SshKeysUnreadableNotice"]
            .Returns(new LocalizedString("SshKeysUnreadableNotice", "Keys unknown for {0}: update the agent"));
        var cut = Render<ServerSshConfigCard>(p => p.Add(x => x.Status, Status(new SshConfigDataDto
        {
            Collected = true,
            UnreadableFiles = ["/etc/ssh/sshd_config.d/50-cloud-init.conf"],
            AuthorizedKeys =
            [
                new AuthorizedKeysFileDto { User = "root", Path = "/root/.ssh/authorized_keys", State = AuthorizedKeysFileState.Unreadable },
                new AuthorizedKeysFileDto { User = "root", Path = "/root/.ssh/authorized_keys2", State = AuthorizedKeysFileState.Absent }
            ]
        })));

        // The three settings are unknown, each a bare "Unknown" badge: no reason repeated under each of them.
        foreach (var name in new[] { "permitrootlogin", "passwordauthentication", "authorizedkeysfile" })
        {
            var row = cut.Find($".ssh-setting-{name}");
            Assert.Contains("SshUnknown", row.TextContent, StringComparison.Ordinal);
            Assert.DoesNotContain("50-cloud-init.conf", row.TextContent, StringComparison.Ordinal);
            Assert.Empty(row.QuerySelectorAll(".ssh-setting-source"));
        }
        var notice = Assert.Single(cut.FindAll(".ssh-unreadable-files"));
        Assert.Contains("Cannot read /etc/ssh/sshd_config.d/50-cloud-init.conf: update the agent", notice.TextContent, StringComparison.Ordinal);
        Assert.Equal(1, CountOf(cut.Markup, "50-cloud-init.conf"));
        // The unreadable keys file is said unknown once, in the notice above the accounts: no "Unknown" badge on a file line
        // and no key count ("0 keys") for an account whose files cannot be read.
        Assert.Contains("Keys unknown for /root/.ssh/authorized_keys: update the agent",
            Assert.Single(cut.FindAll(".ssh-keys-unreadable")).TextContent, StringComparison.Ordinal);
        var account = Assert.Single(cut.FindAll(".ssh-account"));
        Assert.Equal("root", account.QuerySelector(".ssh-account-name")!.TextContent.Trim());
        Assert.Empty(cut.FindAll(".ssh-keys-file"));
        Assert.DoesNotContain("SshKeyCount", account.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("SshUnknown", cut.Find("section.ssh-keys").TextContent, StringComparison.Ordinal);
        Assert.Equal(LyraTone.Warning, ServerSshConfigCard.RootLoginTone(null));
    }

    [Fact]
    public void R15_6_AllKnown_ShowsNoNotice()
    {
        var cut = Render<ServerSshConfigCard>(p => p.Add(x => x.Status, Status(new SshConfigDataDto
        {
            Collected = true,
            PermitRootLogin = new SshSettingDto { Value = "no", Source = "/etc/ssh/sshd_config:3" },
            PasswordAuthentication = new SshSettingDto { Value = "no", Source = "default" },
            AuthorizedKeysFile = new SshSettingDto { Value = ".ssh/authorized_keys", Source = "default" }
        })));

        Assert.Empty(cut.FindAll(".ssh-unreadable-files"));
        Assert.Empty(cut.FindAll(".ssh-keys-unreadable"));
    }

    // R15-6: one line per key, the type apart from the fingerprint; the changes are worded from their neutral form and
    // grouped by the report that brought them.
    [Fact]
    public void R15_6_ReadKeys_OneLineEach_AndChangesWordedAndGrouped()
    {
        Services.GetRequiredService<IStringLocalizer<AppStrings>>()["SshChangeKeyAdded"]
            .Returns(new LocalizedString("SshChangeKeyAdded", "Nouvelle cle ajoutee a {0} ({1} {2})."));
        Services.GetRequiredService<IStringLocalizer<AppStrings>>()["SshChangeSettingChanged"]
            .Returns(new LocalizedString("SshChangeSettingChanged", "{0} est passe a {1} (auparavant {2})."));
        var detected = DateTime.Now.AddHours(-2);
        var older = detected.AddDays(-1);
        var cut = Render<ServerSshConfigCard>(p => p.Add(x => x.Status, Status(
            new SshConfigDataDto
            {
                Collected = true,
                PermitRootLogin = new SshSettingDto { Value = "no", Source = "/etc/ssh/sshd_config:3" },
                AuthorizedKeys =
                [
                    new AuthorizedKeysFileDto
                    {
                        User = "alice",
                        Path = "/home/alice/.ssh/authorized_keys",
                        State = AuthorizedKeysFileState.Read,
                        Keys =
                        [
                            new AuthorizedKeyDto { KeyType = "ssh-rsa", Fingerprint = "SHA256:uk8r4OWgoXqqkyaJlnxSuoizSkl4Ol+CyT/U5k6quaU" },
                            new AuthorizedKeyDto { KeyType = "ssh-ed25519", Fingerprint = "SHA256:second" }
                        ]
                    }
                ]
            },
            new SshConfigChangeDto
            {
                DetectedAt = detected,
                Severity = "Critical",
                Code = "KeyAdded",
                Args = ["/home/alice/.ssh/authorized_keys", "ssh-rsa", "SHA256:uk8r4OWgoXqqkyaJlnxSuoizSkl4Ol+CyT/U5k6quaU"],
                Message = "new key added to /home/alice/.ssh/authorized_keys (ssh-rsa SHA256:uk8r4OWgoXqqkyaJlnxSuoizSkl4Ol+CyT/U5k6quaU)"
            },
            new SshConfigChangeDto
            {
                DetectedAt = detected,
                Severity = "Critical",
                Code = "SettingChanged",
                Args = ["PermitRootLogin", "no", "yes"],
                Message = "PermitRootLogin changed to no (was yes)"
            },
            new SshConfigChangeDto { DetectedAt = older, Severity = "Warning", Message = "stored before the neutral form" })));

        var keys = cut.FindAll(".ssh-key");
        Assert.Equal(2, keys.Count);
        Assert.Equal("ssh-rsa", keys[0].QuerySelector(".ssh-key-type")!.TextContent.Trim());
        Assert.Equal("SHA256:uk8r4OWgoXqqkyaJlnxSuoizSkl4Ol+CyT/U5k6quaU", keys[0].QuerySelector(".ssh-key-fingerprint")!.TextContent.Trim());
        var groups = cut.FindAll(".ssh-change-group");
        Assert.Equal(2, groups.Count);
        var recent = groups[0].QuerySelectorAll(".ssh-change-text").Select(e => e.TextContent.Trim()).ToList();
        Assert.Equal(
            ["Nouvelle cle ajoutee a /home/alice/.ssh/authorized_keys (ssh-rsa SHA256:uk8r4OWgoXqqkyaJlnxSuoizSkl4Ol+CyT/U5k6quaU).",
             "PermitRootLogin est passe a no (auparavant yes)."], recent);
        Assert.Contains("SshChangeCritical", groups[0].TextContent, StringComparison.Ordinal);
        // A change stored before the neutral form keeps its stored sentence.
        Assert.Equal("stored before the neutral form", groups[1].QuerySelector(".ssh-change-text")!.TextContent.Trim());
        Assert.Empty(cut.FindAll(".ssh-no-change"));
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    // R-48, R-49: three blocks stacked (state, keys per account, changes); a phone gets no fixed side-by-side columns.
    [Fact]
    public void R48_KeysAreGroupedPerAccount_InThreeStackedBlocks()
    {
        static AuthorizedKeysFileDto File(string user, string path) => new()
        {
            User = user,
            Path = path,
            State = AuthorizedKeysFileState.Read,
            Keys = [new AuthorizedKeyDto { KeyType = "ssh-ed25519", Fingerprint = "SHA256:" + user }]
        };
        var cut = Render<ServerSshConfigCard>(p => p.Add(x => x.Status, Status(
            new SshConfigDataDto
            {
                Collected = true,
                PermitRootLogin = new SshSettingDto { Value = "no", Source = "default" },
                AuthorizedKeys =
                [
                    File("alice", "/home/alice/.ssh/authorized_keys"),
                    File("alice", "/home/alice/.ssh/authorized_keys2"),
                    File("bob", "/home/bob/.ssh/authorized_keys")
                ]
            })));

        var sections = cut.FindAll("section.ssh-section");
        Assert.Equal(3, sections.Count);
        Assert.Contains("SshConfigurationState", sections[0].TextContent, StringComparison.Ordinal);
        Assert.Contains("SshAuthorizedKeys", sections[1].TextContent, StringComparison.Ordinal);
        Assert.Contains("SshRecentChanges", sections[2].TextContent, StringComparison.Ordinal);
        var accounts = cut.FindAll(".ssh-account");
        Assert.Equal(["alice", "bob"], accounts.Select(a => a.QuerySelector(".ssh-account-name")!.TextContent.Trim()));
        Assert.Equal(2, accounts[0].QuerySelectorAll(".ssh-keys-file").Length);
        // Every file read: the account says how many keys it has.
        Assert.Contains("SshKeyCount", accounts[0].TextContent, StringComparison.Ordinal);
        Assert.Single(accounts[1].QuerySelectorAll(".ssh-keys-file"));
        // Phone: the rows wrap (no nowrap stack) and the long values break instead of widening the card.
        Assert.All(cut.FindAll(".ssh-keys-file .lyra-stack, .ssh-change .lyra-stack"), s => Assert.Contains("wrap", s.ClassName, StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(cut.FindAll(".ssh-wrap"));
    }

    // R-50: the card says when the agent last reported, and says so plainly when the date was never recorded.
    [Fact]
    public void LastReport_ShowsItsDate_AndAnOldStateSaysItIsNotRecorded()
    {
        Services.GetRequiredService<IStringLocalizer<AppStrings>>()["SshLastReport"]
            .Returns(new LocalizedString("SshLastReport", "Last report {0} ({1})"));
        var snapshot = new SshConfigDataDto { Collected = true, PermitRootLogin = new SshSettingDto { Value = "no", Source = "default" } };
        var reportedAt = new DateTime(2026, 10, 22, 14, 43, 0, DateTimeKind.Local);

        var known = Render<ServerSshConfigCard>(p => p.Add(x => x.Status, Status(snapshot) with { LastReportedAt = reportedAt }));
        Assert.Contains("Last report " + reportedAt.ToString("g"), known.Find(".ssh-last-report").TextContent, StringComparison.Ordinal);

        var legacy = Render<ServerSshConfigCard>(p => p.Add(x => x.Status, Status(snapshot)));
        Assert.Contains("SshLastReportUnknown", legacy.Find(".ssh-last-report").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void Overview_HostsTheSshCard()
    {
        ServerOverviewTabsTests.OpenTab(this, "ssh");
        var cut = Render<ServerOverviewSection>(p => p
            .Add(x => x.Server, new ServerDetailDto { Id = 1, Name = "web-1", Status = ServerStatus.Online })
            .Add(x => x.MetricsLoadCompleted, true));

        Assert.NotNull(cut.Find(".ssh-config-card"));
    }
}
