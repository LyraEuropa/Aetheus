// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Tests.Architecture;

public sealed class LinuxAgentInstallerHardeningAuditTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    [Fact]
    public void HealthCheck_RequiresInitialCompatibilityHeartbeatBeforeSuccess()
    {
        var installer = ReadInstaller();

        Assert.Contains("Initial heartbeat sent; agent contract is ready", installer, StringComparison.Ordinal);
        Assert.Contains("_hc_enrolled", installer, StringComparison.Ordinal);
        Assert.Contains("_hc_contract_ready", installer, StringComparison.Ordinal);
        Assert.Matches(
            @"# Positive signals\.\s+if \[ \""\$_hc_enrolled\"" -eq 1 \] && \[ \""\$_hc_contract_ready\"" -eq 1 \]; then[\s\S]*?return 0\s+fi",
            installer);
    }

    [Fact]
    public void ServiceUnit_CreatesAgentFilesWithPrivateUmask()
    {
        // The unit is the agent/aetheus-agent.service template the installer renders.
        Assert.Contains(
            "render_host_config agent/aetheus-agent.service \"$SYSTEMD_UNIT_PATH\"",
            ReadInstaller(),
            StringComparison.Ordinal);
        Assert.Contains(
            "User=#{AGENT_USER}#\nGroup=#{AGENT_GROUP}#\nUMask=0077\nWorkingDirectory=#{INSTALL_DIR}#",
            LinuxHostConfigTemplates.Read("agent/aetheus-agent.service"),
            StringComparison.Ordinal);
    }

    /// <summary>The installer-rendered unit requires NoNewPrivileges=true when no sudo grant is
    /// enabled.</summary>
    [Fact]
    public void ServiceUnit_WithoutElevation_RendersNoNewPrivilegesTrue()
    {
        var installer = ReadInstaller().Replace("\r\n", "\n", StringComparison.Ordinal);
        var unitWriter = installer[installer.IndexOf("write_systemd_unit() {", StringComparison.Ordinal)..];
        var sandboxed = unitWriter[unitWriter.IndexOf("    else\n", StringComparison.Ordinal)..];
        sandboxed = sandboxed[..sandboxed.IndexOf("\n    fi\n", StringComparison.Ordinal)];
        var assignment = System.Text.RegularExpressions.Regex.Match(sandboxed, "NNP_BLOCK=\"([^\"]*)\"");
        Assert.True(assignment.Success, "the sandboxed branch of write_systemd_unit must set NNP_BLOCK");

        var rendered = LinuxHostConfigTemplates.Read("agent/aetheus-agent.service")
            .Replace("#{NNP_BLOCK}#", assignment.Groups[1].Value, StringComparison.Ordinal);

        Assert.Contains(
            "# --- Security hardening ---\n"
            + "# Fully sandboxed: no sudo grant, so privilege escalation is blocked outright.\n"
            + "NoNewPrivileges=true\n"
            + "#{PROTECT_SYSTEM_BLOCK}#\n",
            rendered,
            StringComparison.Ordinal);
        // The elevated branch is unchanged: it still relaxes the flag for the sudo grant.
        Assert.Contains("NoNewPrivileges=false\"", unitWriter, StringComparison.Ordinal);
    }

    [Fact]
    public void ApacheManage_PreservesSharedHostVhosts()
    {
        var installer = ReadInstaller();

        Assert.Contains("chmod +t \"$d\"", installer, StringComparison.Ordinal);
        Assert.Contains("setfacl -x \"d:u:$AGENT_USER\" \"$d\"", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("setfacl -d -m \"u:$AGENT_USER:rwx\"", installer, StringComparison.Ordinal);
        Assert.Contains("head -n 1 \"$f\" | grep -Fq '# Managed by Aetheus'", installer, StringComparison.Ordinal);
        Assert.Contains("chown -h \"$AGENT_USER:$AGENT_GROUP\" \"$enabled\"", installer, StringComparison.Ordinal);
    }

    /// <summary>
    /// The typed blue-green switch invokes its reload helper as <c>sudo -n &lt;path&gt;</c> with argv
    /// exactly one element, so it cannot reach the three-word <c>systemctl reload</c> grant. This
    /// pins the dedicated helper: no arguments, a configtest that refuses to apply a rejected
    /// configuration (a reload that returns success without applying anything would report a cutover
    /// that never happened), and a sudoers entry naming its exact absolute path.
    /// </summary>
    [Fact]
    public void ApacheReloadHelper_ValidatesBeforeApplyingAndIsGrantedByExactPath()
    {
        var installer = ReadInstaller();
        // The helper and its sudoers drop-in are templates the installer renders.
        var helper = LinuxHostConfigTemplates.Read("apache/aetheus-apache-reload");
        var sudoers = LinuxHostConfigTemplates.Read("apache/sudoers.d/aetheus-apache");

        Assert.Contains(
            "APACHE_RELOAD_HELPER_PATH=\"/usr/local/lib/aetheus/aetheus-apache-reload\"",
            installer, StringComparison.Ordinal);
        Assert.Contains(
            "render_host_config apache/aetheus-apache-reload \"$APACHE_RELOAD_HELPER_PATH\"",
            installer, StringComparison.Ordinal);
        Assert.Contains(
            "[ \"$#\" -eq 0 ] || { echo \"aetheus-apache-reload accepts no arguments\" >&2; exit 2; }",
            helper, StringComparison.Ordinal);
        Assert.Contains(
            "/usr/sbin/apache2ctl configtest || { echo \"aetheus-apache-reload: configuration rejected; nothing applied\" >&2; exit 1; }",
            helper, StringComparison.Ordinal);
        Assert.Contains("exec /bin/systemctl reload apache2.service", helper, StringComparison.Ordinal);
        Assert.Contains("#{APACHE_RELOAD_HELPER_PATH}#", sudoers, StringComparison.Ordinal);
        Assert.Contains("chown root:root \"$APACHE_RELOAD_HELPER_PATH\"", installer, StringComparison.Ordinal);
        Assert.Contains("chmod 755 \"$APACHE_RELOAD_HELPER_PATH\"", installer, StringComparison.Ordinal);
        // A rejected sudoers file must leave no helper behind that nothing is allowed to invoke.
        Assert.Contains("rm -f \"$APACHE_RELOAD_HELPER_PATH\"", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void ApacheAndCertbot_KeepStrictSystemProtectionWithTargetedWritablePaths()
    {
        var installer = ReadInstaller();

        Assert.Contains("PROTECT_SYSTEM_BLOCK=\"ProtectSystem=strict\"", installer, StringComparison.Ordinal);
        Assert.Contains("READ_WRITE_PATHS_BLOCK=\"$READ_WRITE_PATHS_BLOCK /etc/apache2\"", installer, StringComparison.Ordinal);
        Assert.Contains(
            "make_host_folder /etc/letsencrypt /var/lib/letsencrypt /var/log/letsencrypt",
            installer,
            StringComparison.Ordinal);
        Assert.Contains(
            "/etc/letsencrypt /var/lib/letsencrypt /var/log/letsencrypt",
            installer,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "package/mail/deploy/apache-manage/certbot-manage grants write system paths",
            installer,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// INST-27d: certbot puts cli.ini above the renewal file of every certificate, so an authenticator or a web root
    /// written there by the installer breaks the renewal of each certificate issued another way (nginx plugin, proved by
    /// tests/agent-installer-uninstall). The installer removes the block older versions wrote, on an update as on an uninstall.
    /// </summary>
    [Fact]
    public void Certbot_NoMethodIsImposedOnTheCertificatesOfTheServer()
    {
        var installer = ReadInstaller().Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.DoesNotContain("'authenticator = webroot'", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("webroot-path = $", installer, StringComparison.Ordinal);
        Assert.DoesNotContain(">> \"$CERTBOT_CLI_INI\"", installer, StringComparison.Ordinal);
        Assert.Contains("\n    remove_certbot_cli_block\n", Function(installer, "write_certbot_conventions"), StringComparison.Ordinal);
        Assert.Contains("\n    remove_certbot_cli_block\n", Function(installer, "remove_certbot_conventions"), StringComparison.Ordinal);
        // The block may be the only place that names the web root of a certificate: it is recorded before the block goes.
        foreach (var name in new[] { "write_certbot_conventions", "remove_certbot_conventions" })
        {
            var function = Function(installer, name);
            Assert.InRange(function.IndexOf("record_acme_webroots\n", StringComparison.Ordinal), 0, function.IndexOf("remove_certbot_cli_block\n", StringComparison.Ordinal));
        }

        // Only the agent's own certificates are moved; converting the others is the "Normalize" action, which asks first.
        Assert.Contains("\"$CERTBOT_MANAGE_HELPER_PATH\" normalize-own", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("\"$CERTBOT_MANAGE_HELPER_PATH\" normalize;", installer, StringComparison.Ordinal);
    }

    /// <summary>INST-27e: every root helper the installer can put in its helper folder is removed by --purge, so the folder
    /// goes with them. The list is read from the installer itself: a new helper cannot be forgotten.</summary>
    [Fact]
    public void Purge_RemovesEveryHelperTheInstallerWrites()
    {
        var installer = ReadInstaller().Replace("\r\n", "\n", StringComparison.Ordinal);
        var purge = installer[installer.IndexOf("if [ \"$MODE\" = \"purge\" ]; then", StringComparison.Ordinal)..installer.IndexOf("# Mode: UPGRADE", StringComparison.Ordinal)];
        var removal = purge
            + Function(installer, "remove_host_reboot") + Function(installer, "remove_system_update")
            + Function(installer, "restore_apache_log_retention");
        var helpers = System.Text.RegularExpressions.Regex.Matches(
                installer, "^([A-Z_]+)=\"(?:/usr/local/lib/aetheus|\\$AETHEUS_HELPER_DIR)/[^\"]+\"$",
                System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(match => match.Groups[1].Value).ToList();

        Assert.True(helpers.Count >= 20, $"only {helpers.Count} helper paths were found");
        Assert.All(helpers, helper => Assert.Contains($"\"${helper}\"", removal, StringComparison.Ordinal));
        Assert.Contains("remove_folder_if_empty \"$AETHEUS_HELPER_DIR\"", purge, StringComparison.Ordinal);
    }

    /// <summary>INST-27c: an address the root update supervisor refuses is refused before the installed agent is touched.</summary>
    [Fact]
    public void Install_RefusesAnUnusableAddressBeforeStoppingTheAgent()
    {
        var installer = ReadInstaller().Replace("\r\n", "\n", StringComparison.Ordinal);
        var install = installer[installer.IndexOf("# Mode: INSTALL (default)", StringComparison.Ordinal)..];

        var refusal = install.IndexOf("if ! update_server_url_valid \"$SERVER_URL\"; then", StringComparison.Ordinal);
        Assert.True(refusal > 0, "the address is not checked by the install itself");
        Assert.True(refusal < install.IndexOf("\nstop_and_disable_service\n", StringComparison.Ordinal));
    }

    private static string Function(string installer, string name)
    {
        var start = installer.IndexOf($"\n{name}() {{\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{name} is not in the installer");
        return installer[start..(installer.IndexOf("\n}\n", start, StringComparison.Ordinal) + 3)];
    }

    [Fact]
    public void Homes_StayHidden_SaveTheSnapDataDirectoryCertbotNeeds()
    {
        // Snap certbot cannot start without /root/snap (nightly 2503, 2026-10-02); nothing wider opens.
        var installer = ReadInstaller();
        var unit = LinuxHostConfigTemplates.Read("agent/aetheus-agent.service");

        Assert.Contains("#{PROTECT_HOME_BLOCK}#", unit, StringComparison.Ordinal);
        Assert.Contains("PROTECT_HOME_BLOCK=\"ProtectHome=true\"", installer, StringComparison.Ordinal);
        Assert.Contains("PROTECT_HOME_BLOCK=\"ProtectHome=tmpfs\nBindPaths=-/root/snap\"", installer, StringComparison.Ordinal);
        // The self-update worker hides the homes too: a bare mkdir there aborted the upgrade (2026-10-03).
        Assert.Contains("if ! make_host_folder /root/snap 2>/dev/null; then", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("\n        mkdir -p /root/snap\n", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("ProtectHome=false", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("ProtectHome=read-only", installer, StringComparison.Ordinal);
    }

    /// <summary>
    /// The effective home rule once the SSH binds are added: `ProtectHome=tmpfs` exists from systemd 242
    /// only, an older systemd ignores the value and leaves the homes readable. The installer therefore
    /// switches to tmpfs and binds the .ssh directories only behind a version test, and an unreadable
    /// version counts as too old.
    /// </summary>
    [Fact]
    public void SshBinds_TurnTheHomesIntoTmpfsOnlyBehindTheSystemdVersionCheck()
    {
        var installer = ReadInstaller();

        // The default is still the full protection; tmpfs is written by exactly two places: the certbot
        // opt-in (pre-existing) and the SSH binds below.
        Assert.Contains("PROTECT_HOME_BLOCK=\"ProtectHome=true\"", installer, StringComparison.Ordinal);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(installer, "PROTECT_HOME_BLOCK=\"ProtectHome=tmpfs").Count);

        var versionCheck = installer.IndexOf("if [ \"$(systemd_major_version)\" -ge 242 ]; then", StringComparison.Ordinal);
        var fill = installer.IndexOf("_ssh_bind=\"$_ssh_bind -$_ssh_dir\"", StringComparison.Ordinal);
        var useBinds = installer.IndexOf("if [ -n \"$_ssh_bind\" ]; then", StringComparison.Ordinal);
        var tmpfs = installer.IndexOf("PROTECT_HOME_BLOCK=\"ProtectHome=tmpfs\"\n", StringComparison.Ordinal);
        var bind = installer.IndexOf("BindReadOnlyPaths=${_ssh_bind# }", StringComparison.Ordinal);
        Assert.True(versionCheck > 0, "the systemd version test is missing");
        Assert.True(versionCheck < fill && fill < useBinds, "the binds are built outside the version test");
        Assert.True(useBinds < tmpfs && tmpfs < bind, "tmpfs and the binds are set before the binds exist");
        Assert.Contains("[ -n \"$_ssh_bind\" ]", installer, StringComparison.Ordinal);

        // An unreadable version is 0, so it is treated as too old and the homes keep ProtectHome=true.
        Assert.Contains("systemd_major_version() {", installer, StringComparison.Ordinal);
        Assert.Contains("\"\"|*[!0-9]*) echo 0 ;;", installer, StringComparison.Ordinal);
    }

    /// <summary>
    /// The agent reads the kernel messages (OOM victim name) and the SSH configuration with read-only
    /// rights: the journal group and read ACLs. Neither is allowed to become a capability, a kernel-log
    /// write path or a write grant (docs/contracts/security.md, "Read-only host observation rights").
    /// </summary>
    [Fact]
    public void ReadOnlyObservation_GrantsReadRightsOnly_AndKeepsTheKernelLogProtection()
    {
        var installer = ReadInstaller();
        var unit = LinuxHostConfigTemplates.Read("agent/aetheus-agent.service");
        var helper = LinuxHostConfigTemplates.Read("agent/aetheus-agent-read-grant");

        // Kernel messages come from the journal group; ProtectKernelLogs stays on and no capability is added.
        Assert.Contains("ProtectKernelLogs=true", unit, StringComparison.Ordinal);
        Assert.Contains("#{JOURNAL_GROUP_BLOCK}#", unit, StringComparison.Ordinal);
        Assert.Contains("SupplementaryGroups=systemd-journal", installer, StringComparison.Ordinal);
        foreach (var text in new[] { unit, installer, helper })
        {
            Assert.DoesNotContain("ProtectKernelLogs=false", text, StringComparison.Ordinal);
            Assert.DoesNotContain("CAP_SYSLOG", text, StringComparison.Ordinal);
            Assert.DoesNotContain("AmbientCapabilities", text, StringComparison.Ordinal);
        }

        // The ACL helper runs as root from a unit of its own (a bind mount of the agent unit would make the
        // files read-only for setfacl, even under the '+' prefix), its failure never stops the agent (Wants=,
        // not Requires=), and the installer renders it root-owned and not writable by anyone else.
        var grantUnit = LinuxHostConfigTemplates.Read("agent/aetheus-agent-read-grant.service");
        Assert.Contains("Wants=network-online.target aetheus-agent-read-grant.service", unit, StringComparison.Ordinal);
        Assert.Contains("After=network-online.target aetheus-agent-read-grant.service", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("Requires=aetheus-agent-read-grant", unit, StringComparison.Ordinal);
        Assert.Contains("Before=aetheus-agent.service", grantUnit, StringComparison.Ordinal);
        Assert.Contains("ExecStart=#{AGENT_READ_GRANT_HELPER_PATH}#", grantUnit, StringComparison.Ordinal);
        Assert.Contains("NoNewPrivileges=true", grantUnit, StringComparison.Ordinal);
        // Root is held to reading any file and writing the ACL of a file it does not own, nothing else.
        var grantSettings = grantUnit.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && line[0] != '#').ToList();
        Assert.Contains("CapabilityBoundingSet=CAP_FOWNER CAP_DAC_READ_SEARCH", grantSettings);
        Assert.DoesNotContain(grantSettings, line => line.Contains("CAP_DAC_OVERRIDE", StringComparison.Ordinal));
        Assert.Contains(
            "render_host_config agent/aetheus-agent-read-grant \"$AGENT_READ_GRANT_HELPER_PATH\"",
            installer, StringComparison.Ordinal);
        Assert.Contains(
            "render_host_config agent/aetheus-agent-read-grant.service \"$AGENT_READ_GRANT_SERVICE_PATH\"",
            installer, StringComparison.Ordinal);
        Assert.Contains("chown root:root \"$AGENT_READ_GRANT_HELPER_PATH\"", installer, StringComparison.Ordinal);
        Assert.Contains("chmod 755 \"$AGENT_READ_GRANT_HELPER_PATH\"", installer, StringComparison.Ordinal);

        // Every grant it makes is a read (r) or a directory traverse (x), nothing else, through setfacl on
        // the open file.
        var grants = helper.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("change \"$ACTION\"", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(3, grants.Count);
        Assert.All(grants, line => Assert.Matches(@" [rx]$", line));
        Assert.Contains("setfacl -m \"u:$AGENT:$5\" /proc/self/fd/3", helper, StringComparison.Ordinal);

        // Where the homes are an empty tmpfs, only the .ssh directories are bound in, read-only.
        Assert.Contains("BindReadOnlyPaths=${_ssh_bind# }", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("BindPaths=${_ssh_bind", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void MailManage_UsesLiteralKeyFilteringAndOwnsBothDkimOutputs()
    {
        // The helper is the mail/mail-manage template the installer renders.
        Assert.Contains(
            "render_host_config mail/mail-manage \"$MAIL_MANAGE_HELPER_PATH\"",
            ReadInstaller(),
            StringComparison.Ordinal);
        var installer = LinuxHostConfigTemplates.Read("mail/mail-manage");

        Assert.Contains("without_space_key() { awk -v key=\"$1\" '$1 != key'", installer, StringComparison.Ordinal);
        Assert.Contains("without_colon_key() { awk -F: -v key=\"$1\" '$1 != key'", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("grep -v \"^$email ", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("grep -v \"^$email:", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("grep -v \"^\\*@$domain ", installer, StringComparison.Ordinal);
        // DKIM keys are scoped by domain and owned by opendkim, with private mode 600 and public
        // mode 644 for agent inventory.
        Assert.Contains("chown -R opendkim:opendkim \"/etc/opendkim/keys/$d\"", installer, StringComparison.Ordinal);
        Assert.Contains("chmod 600 \"/etc/opendkim/keys/$d/$s.private\"", installer, StringComparison.Ordinal);
        Assert.Contains("chmod 644 \"/etc/opendkim/keys/$d/$s.txt\"", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void InPlaceUpgrade_RunsOnlyWhatRootAloneCanChange()
    {
        // Root runs the installer and renders agent-host-config/ from INSTALL_DIR on an in-place upgrade:
        // the install and the upgrade keep both root's (never the blanket chown of INSTALL_DIR to the
        // agent), the folder is root's and sticky, and the re-execution refuses anything another account
        // could change, before any copy. The behaviour is proved in tests/js/deploy/install-agent-linux.test.mjs.
        var installer = ReadInstaller();
        Assert.DoesNotContain("chown -R \"$AGENT_USER:$AGENT_GROUP\" \"$INSTALL_DIR\"\n", installer.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("chown root:\"$AGENT_GROUP\" \"$INSTALL_DIR\"", installer, StringComparison.Ordinal);
        Assert.Contains("chmod 1775 \"$INSTALL_DIR\"", installer, StringComparison.Ordinal);
        Assert.Contains("chown -R root:root \"$_oid_entry\"", installer, StringComparison.Ordinal);
        Assert.Contains("find \"$1\" \\( ! -user \"$(id -u)\" -o -perm -g+w -o -perm -o+w -o -type l \\) -print", installer, StringComparison.Ordinal);
        Assert.Contains("refuse_unsafe_in_place_upgrade \"$_rus_unsafe\" \"$@\"", installer, StringComparison.Ordinal);
        Assert.Contains("UPGRADE_STAGING_PARENT=\"/var/tmp\"", installer, StringComparison.Ordinal);
        Assert.True(
            installer.IndexOf("refuse_unsafe_in_place_upgrade \"$_rus_unsafe\" \"$@\"", StringComparison.Ordinal)
            < installer.IndexOf("mktemp -d \"$UPGRADE_STAGING_PARENT/aetheus-agent-upgrade.XXXXXX\"", StringComparison.Ordinal),
            "the refusal comes before the private copy is made");
        var worker = LinuxHostConfigTemplates.Read("agent-update/agent-posture-upgrade");
        Assert.DoesNotContain("chown -R aetheus-agent:aetheus-agent \"$install_dir\"\n", worker.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("chmod 1775 \"$install_dir\"", worker, StringComparison.Ordinal);
    }

    [Fact]
    public void UpdateSupervisor_NeverTakesItsDownloadUrlFromAgentWritableConfig()
    {
        // The root supervisor downloads and installs what it finds at /etc/aetheus-agent-update-url. The
        // agent account writes appsettings.json, so its ServerUrl must never rewrite that file: an upgrade
        // and a bootstrap keep the URL root pinned (operator --server-url aside), and the worker refuses a
        // URL file root does not own alone. Behaviour: tests/js/deploy/install-agent-linux.test.mjs.
        var installer = ReadInstaller().ReplaceLineEndings("\n");
        Assert.DoesNotContain("install_agent_update_supervisor \"$EXISTING_URL\"", installer, StringComparison.Ordinal);
        Assert.Equal(2, installer.Split("install_agent_update_supervisor \"$UPDATE_SERVER_URL\"").Length - 1);
        Assert.Equal(2, installer.Split("resolve_update_server_url \"$EXISTING_URL\" || exit 1").Length - 1);
        var worker = LinuxHostConfigTemplates.Read("agent-update/agent-posture-upgrade").ReplaceLineEndings("\n");
        Assert.Contains("phase=\"untrusted-server-url\"; exit 21", worker, StringComparison.Ordinal);
        Assert.True(
            worker.IndexOf("untrusted-server-url", StringComparison.Ordinal)
            < worker.IndexOf("server_url=\"$(head -n 1 \"$server_url_file\"", StringComparison.Ordinal),
            "the URL file is checked before it is read");
        Assert.DoesNotContain("ServerUrl", worker, StringComparison.Ordinal);
        // No trust on first use: a host where root never pinned a URL is refused until the operator gives
        // --server-url; the agent's ServerUrl is never pinned, not even once.
        Assert.DoesNotContain("UPDATE_SERVER_URL=\"$_rusu_agent_url\"", installer, StringComparison.Ordinal);
        Assert.Contains(
            "sudo sh install-agent-linux.sh --$MODE --server-url <API URL of your Aetheus server>",
            installer,
            StringComparison.Ordinal);
    }

    [Fact]
    public void UpdateSupervisor_DownloadsOnlyOverAnchoredUrlsHttpsRedirectsAndStrictVersions()
    {
        // Follow-up of the URL pin (971fc35e1): one anchored URL check shared word for word by the installer
        // and the root worker (http only to the loopback host itself), no redirect off HTTPS, and a request
        // version that cannot carry '/' or '..' into the download path. Behaviour:
        // tests/js/deploy/install-agent-linux.test.mjs.
        var installer = ReadInstaller().ReplaceLineEndings("\n");
        var worker = LinuxHostConfigTemplates.Read("agent-update/agent-posture-upgrade").ReplaceLineEndings("\n");
        var installerCheck = ShellFunction(installer, "update_server_url_valid");
        Assert.Equal(installerCheck, ShellFunction(worker, "update_server_url_valid"));
        Assert.DoesNotContain("http://localhost*", installer + worker, StringComparison.Ordinal);
        Assert.DoesNotContain("http://127.0.0.1*", installer + worker, StringComparison.Ordinal);
        Assert.Contains("update_server_url_valid \"$server_url\" || { phase=\"invalid-server-url\"; exit 16; }", worker, StringComparison.Ordinal);
        Assert.Contains("curl -fSL --proto \"$download_protocol\" --proto-redir =https ", worker, StringComparison.Ordinal);
        Assert.Contains("https://*) download_protocol=\"=https\" ;;", worker, StringComparison.Ordinal);
        Assert.Equal(1, worker.Split("curl ").Length - 1);
        Assert.Contains("release_version_valid \"$target_version\" || { phase=\"invalid-version\"; exit 10; }", worker, StringComparison.Ordinal);
        Assert.Contains(
            "[ \"$archive_name\" = \"aetheus-agent-linux-x64-v$target_version.tar.gz\" ] || { phase=\"invalid-archive-name\"; exit 11; }",
            worker,
            StringComparison.Ordinal);
        Assert.True(
            worker.IndexOf("release_version_valid \"$target_version\"", StringComparison.Ordinal)
            < worker.IndexOf("curl -fSL", StringComparison.Ordinal),
            "the version is checked before any download");
    }

    private static string ShellFunction(string script, string name)
    {
        var start = script.IndexOf($"\n{name}() {{\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{name}() is defined");
        var end = script.IndexOf("\n}\n", start + 1, StringComparison.Ordinal);
        return script[(start + 1)..(end + 3)];
    }

    private static string ReadInstaller() =>
        File.ReadAllText(Path.Combine(RepoRoot, "deploy", "agent-installer", "install-agent-linux.sh"));

    private static string FindRepoRoot() => Aetheus.Back.Tests.Architecture.RepositoryScan.Root;
}
