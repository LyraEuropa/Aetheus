// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Functions;

/// <summary>One warning of a project's build. <paramref name="File"/> is relative to the workspace with '/' separators, or
/// null when the tool names none (npm); <paramref name="Line"/> is null when the tool gives no position.</summary>
internal sealed record BuildWarning(string Tool, string Code, string? File, int? Line, string Message);

/// <summary>What the logs of a build say: the tools whose build output was recognised, and the warnings, each once.
/// No tool means nobody built anything these logs can prove.</summary>
internal sealed record BuildWarningLog(bool BuiltWithMsBuild, bool RanNpm, IReadOnlyList<BuildWarning> Warnings);
