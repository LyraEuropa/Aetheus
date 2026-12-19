// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

internal static class AnalysisMetricIdentity
{
    public static string Build(string key, string? scope, string? language, string? filePath, string? symbol) =>
        string.Join('|', Normalize(key), Normalize(scope), Normalize(language), NormalizePath(filePath), Normalize(symbol));

    /// <summary>The module a report speaks for: the file it was published from (a coverage or mutation report per
    /// product), else nothing. Two reports of one scanner in one run (one per product) carry metrics of the same
    /// identity; the module tells them apart, for the finding a crossed rule produces and for the previous value a
    /// degradation is read against.</summary>
    public static string? ModuleOf(AnalysisReport report) => ModuleOf(report.StepName, report.ReportPath);

    public static string? ModuleOf(string? stepName, string? reportPath) =>
        string.IsNullOrWhiteSpace(stepName)
            ? string.IsNullOrWhiteSpace(reportPath) ? null : reportPath
            : stepName;

    private static string Normalize(string? value) => value?.Trim().ToLowerInvariant() ?? string.Empty;
    private static string NormalizePath(string? value) => Normalize(value).Replace('\\', '/');
}
