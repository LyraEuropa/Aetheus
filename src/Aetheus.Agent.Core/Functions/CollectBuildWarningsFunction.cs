// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// The <c>collect-build-warnings</c> function (ADR-067, user decision 2026-12-26: a grade A means perfect). Reads the logs
/// the CI kept of the project's build commands and writes the warnings as SARIF, which the quality pipeline publishes as
/// findings of category <c>build-warnings</c>. A warning never fails the step: it costs the grade, not the build.
///
/// Zero is a measure, silence is not. When no log shows an MSBuild build, or for a repository without a .NET solution or
/// project no npm run, nothing is written and <c>BUILD_WARNINGS_MEASURED</c> is false: the grade then lists the measure as
/// missing.
/// </summary>
public sealed class CollectBuildWarningsFunction : IPipelineFunction
{
    /// <summary>How deep a solution or project file is looked for, the depth of the generic CI's own search and one more.</summary>
    private const int ProjectSearchDepth = 4;

    private const int LoggedWarnings = 50;

    private static readonly string[] s_dotnetFiles = ["*.sln", "*.slnx", "*.slnf", "*.csproj", "*.fsproj", "*.vbproj"];

    public string Name => PipelineBuildFunctions.CollectBuildWarnings.Name;

    public async Task<PipelineFunctionResult> ExecuteAsync(PipelineFunctionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(context.Workspace))
            return PipelineFunctionResult.Failure("The workspace is not set.");

        var output = Path.Combine(context.Workspace, context.Parameters["output"]);
        // A report of an earlier build must not speak for this one.
        if (File.Exists(output)) File.Delete(output);
        var logs = Path.Combine(context.Workspace, context.Parameters["logs"]);
        var files = Directory.Exists(logs)
            ? Directory.GetFiles(logs, "*.log", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal).ToArray()
            : [];
        var reader = new BuildWarningLogReader(context.Workspace);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            reader.Read(File.ReadLines(file));
        }
        var log = reader.Complete();

        if (NotMeasuredReason(context.Workspace, files.Length, log) is { } reason)
        {
            context.SetOutput("BUILD_WARNINGS_MEASURED", "false");
            context.SetOutput("BUILD_WARNINGS_COUNT", string.Empty);
            await context.Log($"Build warnings not measured: {reason}", TaskLogLevel.Warning).ConfigureAwait(false);
            return PipelineFunctionResult.Success();
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, BuildWarningsSarif.Write(log), cancellationToken).ConfigureAwait(false);
        context.SetOutput("BUILD_WARNINGS_MEASURED", "true");
        context.SetOutput("BUILD_WARNINGS_COUNT", log.Warnings.Count.ToString(CultureInfo.InvariantCulture));
        await LogAsync(context, log).ConfigureAwait(false);
        return PipelineFunctionResult.Success();
    }

    private static string? NotMeasuredReason(string workspace, int logCount, BuildWarningLog log)
    {
        if (logCount == 0) return "the build kept no log.";
        if (log.BuiltWithMsBuild) return null;
        if (HoldsDotnetProject(workspace)) return "the repository holds a .NET project and no log shows an MSBuild build.";
        return log.RanNpm ? null : "no log shows a build this function reads (MSBuild, npm).";
    }

    private static bool HoldsDotnetProject(string workspace)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = ProjectSearchDepth, IgnoreInaccessible = true };
        return s_dotnetFiles.Any(pattern => Directory.EnumerateFiles(workspace, pattern, options)
            .Any(file => !Path.GetRelativePath(workspace, file).Split(Path.DirectorySeparatorChar).Contains("node_modules", StringComparer.Ordinal)));
    }

    private static async Task LogAsync(PipelineFunctionContext context, BuildWarningLog log)
    {
        await context.Log($"{log.Warnings.Count} distinct build warning(s).").ConfigureAwait(false);
        foreach (var warning in log.Warnings.Take(LoggedWarnings))
        {
            var where = warning.File is null ? warning.Tool
                : warning.Line is { } line ? $"{warning.File}({line.ToString(CultureInfo.InvariantCulture)})"
                : warning.File;
            await context.Log($"{where}: {warning.Code}: {warning.Message}", TaskLogLevel.Warning).ConfigureAwait(false);
        }
        if (log.Warnings.Count > LoggedWarnings)
            await context.Log($"{log.Warnings.Count - LoggedWarnings} more are in the report.").ConfigureAwait(false);
    }
}
