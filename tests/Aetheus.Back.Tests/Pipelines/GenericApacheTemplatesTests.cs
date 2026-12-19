// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Tests.Architecture;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>The generic Apache virtual hosts a new project receives follow Aetheus's own validated ones
/// (<c>.pipeline/configs/apache/aetheus-api-https.conf</c>): an HTTPS virtual host forwards the WebSocket upgrade a
/// SignalR hub or a Blazor Server circuit asks for, and no virtual host writes the <c>access_token</c> a SignalR client
/// sends in the query string into its access log.</summary>
public sealed class GenericApacheTemplatesTests
{
    private const string SanitizeRule = "SetEnvIfExpr \"%{QUERY_STRING} =~ /(^|&)access_token=/\" sanitized_uri";

    public static TheoryData<bool, string, string> HttpsTemplates() => new()
    {
        { false, ProjectConfigFiles.ApiHttps, "#{PORT_BACK}#" },
        { false, ProjectConfigFiles.AppHttps, "#{PORT_FRONT}#" },
        { true, ProjectConfigFiles.ApiHttps, "${#{UPSTREAM_DEFINE}#_BACK_PORT}" },
        { true, ProjectConfigFiles.AppHttps, "${#{UPSTREAM_DEFINE}#_FRONT_PORT}" }
    };

    public static TheoryData<bool, string> AllTemplates() => new()
    {
        { false, ProjectConfigFiles.ApiHttp },
        { false, ProjectConfigFiles.AppHttp },
        { false, ProjectConfigFiles.ApiHttps },
        { false, ProjectConfigFiles.AppHttps },
        { true, ProjectConfigFiles.ApiHttps },
        { true, ProjectConfigFiles.AppHttps }
    };

    [Theory]
    [MemberData(nameof(HttpsTemplates))]
    public void AnHttpsVirtualHost_ForwardsTheWebSocketUpgrade_ToTheSameLoopbackPortAsItsProxy(
        bool blueGreen, string path, string port)
    {
        var lines = Directives(blueGreen, path);

        Assert.Contains("RewriteEngine On", lines);
        Assert.Contains("RewriteCond %{HTTP:Upgrade} websocket [NC]", lines);
        Assert.Contains("RewriteCond %{HTTP:Connection} upgrade [NC]", lines);
        Assert.Contains($"RewriteRule ^/?(.*) ws://127.0.0.1:{port}/$1 [P,L]", lines);
        Assert.Contains($"ProxyPass / http://127.0.0.1:{port}/", lines);
    }

    [Theory]
    [MemberData(nameof(AllTemplates))]
    public void NoVirtualHost_LogsTheAccessTokenOfTheQueryString(bool blueGreen, string path)
    {
        var lines = Directives(blueGreen, path);
        var host = path.Contains("/api-", StringComparison.Ordinal) ? "#{API_HOST}#" : "#{APP_HOST}#";
        var log = path.EndsWith("-https.conf", StringComparison.Ordinal) ? "_ssl_access.log" : "_access.log";

        Assert.Contains(SanitizeRule, lines);
        var customLogs = lines.Where(line => line.StartsWith("CustomLog ", StringComparison.Ordinal)).ToList();
        Assert.Equal(
            [
                $"CustomLog ${{APACHE_LOG_DIR}}/{host}{log} combined env=!sanitized_uri",
                $"CustomLog ${{APACHE_LOG_DIR}}/{host}{log} \"sanitized: %h %l %u %t \\\"%m %U %H\\\" %>s %b\" env=sanitized_uri"
            ],
            customLogs);
    }

    /// <summary>The rules above need mod_rewrite and mod_proxy_wstunnel (mod_setenvif is on by default on Debian, enabled
    /// anyway): a server installed with the agent installer gets them with the proxy modules.</summary>
    [Fact]
    public void TheAgentInstaller_EnablesTheModulesTheTemplatesUse()
    {
        var installer = File.ReadAllText(Path.Combine(RepositoryScan.Root, "deploy", "agent-installer", "install-agent-linux.sh"));

        Assert.Contains("a2enmod proxy proxy_http headers rewrite proxy_wstunnel setenvif >/dev/null 2>&1", installer, StringComparison.Ordinal);
    }

    /// <summary>The template's directive lines, trimmed, comments left out.</summary>
    private static List<string> Directives(bool blueGreen, string path) =>
        ProjectConfigFiles.GenericApacheFiles(includeApi: true, blueGreen)[path]
            .ReplaceLineEndings("\n")
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToList();
}
