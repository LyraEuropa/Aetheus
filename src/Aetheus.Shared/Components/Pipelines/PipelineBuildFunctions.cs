// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// The functions that read what a project's build said, out of <see cref="PipelineFunctionCatalog"/> (which lists them in
/// <see cref="PipelineFunctionCatalog.All"/>) to keep that file within the size budget.
/// </summary>
public static class PipelineBuildFunctions
{
    /// <summary>ADR-067: the warnings of a build as a SARIF log, one result per code, file and line, for a lint step of
    /// category <c>build-warnings</c>. A build nobody could read is not measured: no report, never an empty one.</summary>
    public static readonly PipelineFunctionDescriptor CollectBuildWarnings = new(
        "collect-build-warnings",
        PipelineFunctionAccess.Build,
        "Reads the logs of the project's build and writes its MSBuild, C#, Razor and npm warnings as a SARIF log, once per code, file and line. Logs that hold no trace of a build write no report and publish BUILD_WARNINGS_MEASURED=false: not measured, never zero warning. Never fails on a warning.",
        [
            new PipelineFunctionParameter("logs", Required: true, "Directory holding the build logs (*.log), relative to the workspace. An absent one is not measured."),
            new PipelineFunctionParameter("output", Required: true, "SARIF log to write, relative to the workspace. An earlier one is removed first.")
        ],
        ["BUILD_WARNINGS_MEASURED", "BUILD_WARNINGS_COUNT"])
    {
        OptionalCapability = AgentCapabilities.BuildWarningsFunction
    };
}
