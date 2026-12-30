// SPDX-License-Identifier: EUPL-1.2
using System.Linq.Expressions;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

internal static class AnalysisMetricIdentity
{
    public static string Build(string key, string? scope, string? language, string? filePath, string? symbol) =>
        string.Join('|', Normalize(key), Normalize(scope), Normalize(language), NormalizePath(filePath), Normalize(symbol));

    /// <summary>The module a report speaks for: the file it was published from (a coverage or mutation report per
    /// product), else nothing. Two reports of one scanner in one run (one per product) carry metrics of the same
    /// identity; the module tells them apart, for the finding a crossed rule produces and for the previous value a
    /// degradation is read against. A coverage or mutation report is named after its file, which the agent writes
    /// with the separator of its OS: a module is read with '/' so that a Linux and a Windows agent name one.</summary>
    public static string? ModuleOf(AnalysisReport report) => ModuleOf(report.StepName, report.ReportPath);

    public static string? ModuleOf(string? stepName, string? reportPath) =>
        WithSlashes(PublishedModuleOf(stepName, reportPath));

    /// <summary>The module as the agent wrote it, separators untouched: the only stored trace of the system that took
    /// the measure (<see cref="IsWindowsForm"/>).</summary>
    public static string? PublishedModuleOf(AnalysisReport report) => PublishedModuleOf(report.StepName, report.ReportPath);

    private static string? PublishedModuleOf(string? stepName, string? reportPath) =>
        !string.IsNullOrWhiteSpace(stepName) ? stepName : string.IsNullOrWhiteSpace(reportPath) ? null : reportPath;

    /// <summary>Whether a published path comes from a Windows agent. No column holds the system of a measure: it is
    /// deduced from the path, one backslash being enough (a mixed path is a Windows one). A name without any separator
    /// says nothing of the system: all its measures are then one series, whichever system took them.</summary>
    public static bool IsWindowsForm(string? path) => path?.Contains('\\') == true;

    /// <summary>The reports that speak for a module, whichever separators its path was stored with (mixed ones
    /// included). The same rule as <see cref="ModuleOf(string?, string?)"/>, for the database to evaluate.</summary>
    public static Expression<Func<AnalysisReport, bool>> SpeaksFor(string? publishedModule)
    {
        var module = WithSlashes(publishedModule);
        return report => (string.IsNullOrWhiteSpace(report.StepName)
            ? string.IsNullOrWhiteSpace(report.ReportPath) ? null : report.ReportPath.Replace("\\", "/")
            : report.StepName.Replace("\\", "/")) == module;
    }

    /// <summary>The reports whose module was written by the same system as this one (<see cref="IsWindowsForm"/>).</summary>
    public static Expression<Func<AnalysisReport, bool>> IsFromTheSystemOf(string? publishedModule)
    {
        var windows = IsWindowsForm(publishedModule);
        return report => ((string.IsNullOrWhiteSpace(report.StepName) ? report.ReportPath : report.StepName) ?? string.Empty)
            .Contains("\\") == windows;
    }

    /// <summary>A report's path as a Linux agent writes it; null when there is none.</summary>
    public static string? WithSlashes(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : path.Replace('\\', '/');

    /// <summary>A report's path as a Windows agent writes it, the form rows are stored under when one published
    /// them; null when there is none.</summary>
    public static string? WithBackslashes(string? path) => WithSlashes(path)?.Replace('/', '\\');

    private static string Normalize(string? value) => value?.Trim().ToLowerInvariant() ?? string.Empty;
    private static string NormalizePath(string? value) => Normalize(value).Replace('\\', '/');
}
