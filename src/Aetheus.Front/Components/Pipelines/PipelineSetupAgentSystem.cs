// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Front.Components.Pipelines;

/// <summary>
/// O-16 (ADR-064, "Pipelines sur les deux agents"): the system of the agent a created pipeline runs on. Only a template
/// whose every stage takes its system from the <c>agentOs</c> run parameter can run on a Windows agent: the CI (restore,
/// build and tests of a .NET repository, its POSIX commands in Git for Windows' bash), the quality and the security
/// (ADR-065: their Linux-only steps run in Linux containers of the agent's Docker). The wizard writes a Windows default for
/// the CI alone: the quality and the security need Docker on the agent (a Windows agent without it is refused at
/// placement), so they run there only when a run asks for it (their agentOs parameter, or application-candidate's
/// qualityAgentOs and, from v7, securityAgentOs). Every other generic template pins <c>os: linux</c> (the QA until
/// PLAN-002 L7), so the wizard never offers Windows for them.
/// The template's own default is any since O-34 (CI, quality and security from their 2026-12-15 versions, and
/// application-candidate@8): a pipeline created without a choice writes nothing and each of its stages goes to a capable
/// online agent, Linux or Windows, by the fair choice; a Docker stage only to an agent that reports Docker.
/// The wizard's steps do not ask for the system yet (no tile): <see cref="PipelineSetupYamlInput.AgentOs"/> stays null
/// and every created pipeline keeps the template's default; a Windows CI is chosen at launch (the run's agentOs parameter) or by editing
/// the pipeline's YAML with the block below.
/// </summary>
internal static class PipelineSetupAgentSystem
{
    /// <summary>The run parameter of the templates that run on both agents.</summary>
    public const string Parameter = "agentOs";

    public const string Linux = "linux";

    public const string Windows = "windows";

    /// <summary>The generic templates the wizard writes with a Windows default (ADR-064 inventory, ADR-065).</summary>
    private static readonly string[] WindowsCapableTemplates = [DeliveryTemplateNames.Ci];

    /// <summary>True when the template <paramref name="templateName"/> can run on a Windows agent.</summary>
    public static bool RunsOnWindows(string templateName) =>
        WindowsCapableTemplates.Any(template => DeliveryTemplateNames.Is(templateName, template));

    /// <summary>
    /// The <c>parameters:</c> block a pipeline of <paramref name="templateName"/> is written with: the template's
    /// <c>agentOs</c> declared again with <c>windows</c> as default (a parameter of the pipeline replaces the template's
    /// whole, as the wizard does for <c>deployServer</c>), so a run started by the candidate or a webhook, which takes the
    /// defaults, builds on Windows too. Empty for Linux, for no choice and for a template that does not run on Windows.
    /// </summary>
    public static string ParametersBlock(string templateName, string? agentOs) =>
        string.Equals(agentOs, Windows, StringComparison.Ordinal) && RunsOnWindows(templateName) ? Block(Windows) : string.Empty;

    /// <summary>D18-24f: the block of the two CI pipelines of a desktop application, both written with an explicit default: the
    /// Linux CI (<c>linux</c>) builds and tests the core and checks the control MSI, which fail on a Windows agent, and the Windows
    /// CI (<c>windows</c>) builds the MAUI head and the setup, which fail on Linux; the template's own default (any) would let either
    /// land on the other system.</summary>
    public static string DesktopCiBlock(bool windows) => Block(windows ? Windows : Linux);

    private static string Block(string defaultSystem) =>
        new StringBuilder()
            .Append("parameters:\n")
            .Append("  - name: ").Append(Parameter).Append('\n')
            .Append("    display_name: Agent system\n")
            .Append("    display_name_fr: Système de l'agent\n")
            .Append("    type: choice\n")
            .Append("    allowed_values: [").Append(Linux).Append(", ").Append(Windows).Append("]\n")
            .Append("    default: ").Append(defaultSystem).Append('\n')
            .Append("    advanced: true\n")
            .ToString();
}
