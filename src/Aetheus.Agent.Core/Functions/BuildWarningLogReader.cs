// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// Reads the logs of a project's build into its distinct warnings. MSBuild writes a warning where it happens and again in
/// its summary, once more per target framework, and NuGet's come back at every restore: one code, file and line is one
/// warning (without a line, the message tells two of them apart). Paths are made relative to the workspace, whose place
/// changes from run to run; a warning raised in a file outside it (the .NET SDK's own targets) is given to the project.
///
/// A log is one sequence of builds: each ends with a result and the number of its warnings, compared with the warning lines
/// read since the previous count. "Build succeeded." without what MSBuild writes around it is only a text.
/// </summary>
internal sealed partial class BuildWarningLogReader(string workspace)
{
    /// <summary>The warning reported when MSBuild counted warnings this reader did not find: the build is not clean, and
    /// saying nothing would read as zero.</summary>
    internal const string UnreadCode = "build-warnings-unread";

    private const int MatchTimeoutMilliseconds = 1000;

    private readonly string _root = Slashes(Path.GetFullPath(workspace)).TrimEnd('/') + "/";
    private readonly Dictionary<(string Code, string? File, int? Line, string? Message), BuildWarning> _msBuild = [];
    private readonly NpmWarningLines _npm = new();
    private bool _built;
    private int _unread;

    // The build being read: its warning lines before its result, those its summary repeats, and what it showed of itself.
    private int _raised;
    private int _repeated;
    private bool _inSummary;
    private bool _hasResult;
    private bool _hasTerminalProject;

    // ESC [ ... letter: a colour or a cursor move. ESC ] ... BEL or ESC \: the terminal logger's links and progress.
    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex TerminalCode();

    // "#12 34.5 ": BuildKit's plain progress. "3>" or "3:7>": the MSBuild node, inside it. Read once the colours are gone:
    // a forced colour starts before the node.
    [GeneratedRegex(@"^(?:#\d+ \d+\.\d+ )?(?:\s*\d+(?::\d+)?>)?", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex Prefix();

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Reads one log, from its first line to its last.</summary>
    public void Read(IEnumerable<string> lines)
    {
        StartBuild();
        _hasResult = _hasTerminalProject = false;
        foreach (var raw in lines)
        {
            var line = Prefix().Replace(TerminalCode().Replace(raw, string.Empty), string.Empty).TrimEnd();
            if (line.Length == 0 || _npm.Read(line)) continue;
            if (MsBuildWarningLine.Parse(line.TrimStart()) is { } warning)
                Add(warning);
            else
                ReadTrace(line);
        }
    }

    private void ReadTrace(string line)
    {
        if (MsBuildBuildTrace.IsResult(line))
        {
            _hasResult = _inSummary = true;
            _repeated = 0;
        }
        else if (MsBuildBuildTrace.ReadSummaryCount(line) is { } count)
        {
            if (_hasResult) EndBuild(count);
        }
        else if (MsBuildBuildTrace.ReadTerminalResult(line) is { } terminalCount)
        {
            if (_hasTerminalProject || terminalCount > 0) EndBuild(terminalCount);
        }
        else if (MsBuildBuildTrace.IsTerminalProject(line))
            _hasTerminalProject = true;
        else
            _built |= MsBuildBuildTrace.IsOutput(line);
    }

    private void EndBuild(int announced)
    {
        _built = true;
        _unread += Math.Max(0, announced - Math.Max(_raised, _repeated));
        StartBuild();
    }

    private void StartBuild()
    {
        _raised = _repeated = 0;
        _inSummary = false;
    }

    public BuildWarningLog Complete()
    {
        var warnings = new List<BuildWarning>(_msBuild.Values);
        if (_unread > 0)
            warnings.Add(new BuildWarning(MsBuildWarningLine.Tool, UnreadCode, null, null,
                $"The build announced {_unread} more warning(s) than the warning lines that could be read in its log."));
        warnings.AddRange(_npm.Warnings.DistinctBy(warning => (warning.Code, warning.Message)));
        return new BuildWarningLog(_built, _npm.Ran, warnings);
    }

    private void Add(MsBuildWarningLine.Parsed parsed)
    {
        _built = true;
        if (_inSummary) _repeated++; else _raised++;
        var project = parsed.Project is null ? null : Relative(parsed.Project);
        var origin = MsBuildWarningLine.IsOwnOrigin(parsed.Origin) ? null : Locate(parsed.Origin, parsed.Project);
        // A line only means something in the file it was counted in.
        var line = origin is null ? null : parsed.Line;
        var file = origin ?? project;
        var message = WithoutWorkspace(parsed.Message);
        _msBuild.TryAdd(
            (parsed.Code, file, line, line is null ? message : null),
            new BuildWarning(MsBuildWarningLine.Tool, parsed.Code, file, line, message));
    }

    /// <summary>The origin relative to the workspace; null when it is a file outside it. A path the tool wrote relative to
    /// its project is completed with the project's directory when the file is there.</summary>
    private string? Locate(string origin, string? project)
    {
        if (IsRooted(origin)) return Relative(origin);
        var path = Slashes(origin);
        if (project is not null && Relative(project) is { } owner && Path.GetDirectoryName(owner) is { Length: > 0 } directory)
        {
            var candidate = $"{Slashes(directory)}/{path}";
            if (File.Exists(_root + candidate)) return candidate;
        }
        return path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
    }

    private string? Relative(string path)
    {
        var slashed = Slashes(path);
        if (slashed.StartsWith(_root, PathComparison)) return slashed[_root.Length..];
        return IsRooted(slashed) ? UnderAnotherRoot(slashed) : slashed;
    }

    /// <summary>The same file seen from another root (the sources mounted in a build container, a Windows short name):
    /// the longest end of the path, a directory at least, that names a file of the workspace.</summary>
    private string? UnderAnotherRoot(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return Enumerable.Range(0, Math.Max(0, segments.Length - 1))
            .Select(start => string.Join('/', segments[start..]))
            .FirstOrDefault(candidate => File.Exists(_root + candidate));
    }

    private string WithoutWorkspace(string message) =>
        message
            .Replace(_root, string.Empty, PathComparison)
            .Replace(_root.Replace('/', '\\'), string.Empty, PathComparison);

    // Both systems' rooted forms, whatever the agent: a container of a Windows agent writes Linux paths.
    private static bool IsRooted(string path) =>
        path.StartsWith('/') || path.StartsWith('\\') || (path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':');

    private static string Slashes(string path) => path.Replace('\\', '/');
}
