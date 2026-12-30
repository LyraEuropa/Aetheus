// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// The stable codes a pipeline gives as the reason of a grade cap (user decision 2026-12-21). A code, never a sentence in one
/// language: the front says it in the user's language (resource <c>GradeCapReason_{code}</c>) and the agent logs
/// <see cref="Describe"/>. Any other reason is a free text, shown as it is.
/// </summary>
public static class GradeCapReasons
{
    /// <summary>application-candidate@10: the Windows CI was skipped, no Windows agent was online.</summary>
    public const string WindowsCiSkippedWithoutAgent = "windows-ci-skipped-without-agent";

    /// <summary>application-candidate@10: the run was launched with APPLICATION_WINDOWS_CI_SKIPPED set by hand; no engine
    /// skipped the Windows CI and nobody looked for an agent.</summary>
    public const string WindowsCiDeclaredSkipped = "windows-ci-declared-skipped";

    /// <summary>application-candidate@10: the run was launched with APPLICATION_WINDOWS_CI_PIPELINE emptied while its project
    /// declares one (written by the launch, orchestrator decision 2026-12-22).</summary>
    public const string WindowsCiEmptiedAtLaunch = "windows-ci-emptied-at-launch";

    /// <summary>application-security: the desktop .NET runtime was not checked, for lack of the payload of that Windows
    /// CI.</summary>
    public const string DesktopRuntimeCheckNotDone = "desktop-runtime-check-not-done";

    /// <summary>The name of the run warning that says <see cref="DesktopRuntimeCheckNotDone"/> (<c>RUN_WARNING_CODE</c>).</summary>
    public const string DesktopRuntimeCheckNotDoneWarning = "DesktopRuntimeCheckNotDone";

    /// <summary>The English sentence of a known code; any other reason unchanged.</summary>
    public static string Describe(string reason) => reason switch
    {
        WindowsCiSkippedWithoutAgent => "the Windows CI was skipped, no Windows agent was online",
        WindowsCiDeclaredSkipped => "the run was told that the Windows CI was skipped (APPLICATION_WINDOWS_CI_SKIPPED set by hand)",
        WindowsCiEmptiedAtLaunch =>
            "the run was launched without the Windows CI its project declares (APPLICATION_WINDOWS_CI_PIPELINE emptied)",
        DesktopRuntimeCheckNotDone =>
            "the .NET runtime check of the desktop application was not done: the Windows CI did not run",
        _ => reason
    };

    /// <summary>The name of the run warning a known reason has, else empty: the warning is then its English text alone.</summary>
    public static string WarningName(string reason) =>
        reason == DesktopRuntimeCheckNotDone ? DesktopRuntimeCheckNotDoneWarning : string.Empty;
}
