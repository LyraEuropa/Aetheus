// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;
using Aetheus.Back.Components.Inventory;

namespace Aetheus.Back.Components.Analysis.DependencyBump;

/// <summary>
/// R-98 (user decision 2026-12-09): a .NET image moved to a new patch for a CVE leaves the repository half moved when only its
/// <c>FROM</c> lines change. The packages Microsoft ships in the same servicing train (ASP.NET Core, Extensions, EF Core, the runtime's
/// <c>System.*</c>, <c>Microsoft.NET.*</c>), the <c>dotnet-ef</c> tool and the MSBuild properties that name the runtime patch stay on the
/// old one, and a delivery check that compares them with the image refuses the commit. This moves them in the same edit set, only from
/// exactly the old patch of the same major.minor to the new one, and only the packages nuget.org publishes at the new patch
/// (<see cref="DotnetServicingFeed"/>, read by the caller): a package with no such version is left where it is and named in
/// <see cref="DependencyBumpResult.Reason"/>. Third-party packages (Npgsql and the like) never move, whatever their version. A runtime
/// patch is proved to exist by the image itself, so the runtime properties need no registry. An SDK image moves the <c>global.json</c>
/// SDK version that names its old version exactly; its third number is a feature band, never a runtime patch, so it moves no package.
/// Lock files are named for their package manager, never edited.
/// </summary>
internal static partial class DotnetServicingAlignment
{
    public const string EfTool = "dotnet-ef";

    private const string Docker = "docker";
    private const string SdkImage = "mcr.microsoft.com/dotnet/sdk";
    private const string ToolManifest = "dotnet-tools.json";
    private const string GlobalJson = "global.json";

    private static readonly string[] RuntimeImages =
        ["mcr.microsoft.com/dotnet/aspnet", "mcr.microsoft.com/dotnet/runtime", "mcr.microsoft.com/dotnet/runtime-deps"];

    /// <summary>The packages of the runtime servicing train, by prefix (<c>Microsoft.EntityFrameworkCore</c> itself included).</summary>
    private static readonly string[] TrainPrefixes =
        ["Microsoft.AspNetCore.", "Microsoft.Extensions.", "Microsoft.EntityFrameworkCore", "Microsoft.NET.", "System."];

    /// <summary>MSBuild properties that name the runtime patch, by suffix (<c>AetheusRuntimeImageVersion</c>, <c>RuntimeFrameworkVersion</c>).</summary>
    private static readonly string[] RuntimePropertySuffixes = ["RuntimeImageVersion", "RuntimeFrameworkVersion", "RuntimePackVersion"];

    /// <summary>The patch an image moves from and to, as <c>major.minor.patch</c>; <paramref name="Sdk"/> for an SDK image.</summary>
    public sealed record Train(string Image, string From, string To, bool Sdk);

    /// <summary>The train of <paramref name="request"/>, or null when it is not a .NET image moving to a later patch of the same major.minor.</summary>
    public static Train? TrainOf(DependencyBumpRequest request)
    {
        if (request.Ecosystem != Docker) return null;
        var sdk = request.PackageName == SdkImage;
        if (!sdk && !RuntimeImages.Contains(request.PackageName, StringComparer.Ordinal)) return null;
        if (ParseVersion(request.CurrentVersion) is not { } from || ParseVersion(request.TargetVersion) is not { } to) return null;
        if (from.Major != to.Major || from.Minor != to.Minor || to.Patch <= from.Patch) return null;
        // A runtime image's third number is the runtime patch (11.0.1); an SDK image's is a feature band and patch (11.0.101).
        if (sdk != (from.Patch >= 100) || sdk != (to.Patch >= 100)) return null;
        return new Train(request.PackageName, from.Text, to.Text, sdk);
    }

    /// <summary>The packages declared at exactly the old patch that would move with the image, and <c>dotnet-ef</c> when the tool is
    /// pinned there: each is to be checked on nuget.org at the new patch. Empty for an SDK image and for any other request.</summary>
    public static IReadOnlyList<string> PackagesToCheck(DependencyBumpRequest request, RepositoryFiles files)
    {
        if (TrainOf(request) is not { Sdk: false } train) return [];
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in MsBuildFiles(files))
        {
            foreach (var version in MsBuildDocument.ReadVersions(files.Read(path)!, IsTrainPackage) ?? [])
                if (version.Value == train.From) names.Add(version.PackageName);
        }

        if (files.Paths.Any(path => ToolVersions(path, files.Read(path)!, train.From).Count > 0)) names.Add(EfTool);
        return [.. names];
    }

    /// <summary><paramref name="image"/> (the plan of the <c>FROM</c> lines) with the train moved in the same edit set, or as it is when
    /// the image was refused or is not a .NET image moving to a later patch.</summary>
    public static DependencyBumpResult Extend(DependencyBumpResult image, DependencyBumpRequest request, RepositoryFiles files, DotnetServicingFeed? feed)
    {
        if (image.Outcome == DependencyBumpOutcome.Refused || TrainOf(request) is not { } train) return image;
        var pass = new Pass(image, files, feed);
        var failure = train.Sdk ? AlignGlobalJson(train, pass) : AlignMsBuild(train, pass) ?? AlignTool(train, pass);
        if (failure is not null) return DependencyBumpResult.Refused(DependencyBumpRefusal.EditNotVerified, failure);

        var locks = new SortedDictionary<string, DependencyBumpLockRefresh>(StringComparer.Ordinal);
        foreach (var refresh in image.LockRefreshes) locks[refresh.LockFile] = refresh;
        // A moved runtime property changes the runtime packs a restore resolves, so every lock file under it is refreshed, not only those naming a package.
        foreach (var refresh in NuGetProjectFiles.LocksToRefresh(pass.MovedPackages, files, pass.PackageEdits.Select(path => pass.Edit(path))))
            locks.TryAdd(refresh.LockFile, refresh);
        foreach (var refresh in NuGetProjectFiles.LocksToRefresh(null, files, pass.PropertyEdits.Select(path => pass.Edit(path))))
            locks.TryAdd(refresh.LockFile, refresh);
        return DependencyBumpResult.Done(pass.Edits(), [.. locks.Values], pass.Notice(train), pass.LeftBehind(train));
    }

    private static string? AlignMsBuild(Train train, Pass pass)
    {
        foreach (var path in MsBuildFiles(pass.Files))
        {
            var text = pass.Current(path);
            var packages = MsBuildDocument.ReadVersions(text, IsTrainPackage);
            var properties = MsBuildDocument.ReadProperties(text, IsRuntimeProperty);
            if (packages is null || properties is null) continue;
            var moving = packages.Where(version => version.Value == train.From).Where(version => pass.Available(version.PackageName)).ToList();
            var runtime = properties.Where(property => property.Value == train.From).ToList();
            if (moving.Count + runtime.Count == 0) continue;
            var edited = MsBuildDocument.Replace(text, [.. moving, .. runtime], train.To, out var error);
            if (edited is null) return $"The servicing alignment of '{path}' to {train.To} was refused: {error}";
            pass.Write(path, edited,
                [.. moving.Select(version => new DependencyBumpChange($"{version.ElementName} {version.PackageName} {train.From} -> {train.To} (.NET servicing of {train.Image})", version.Line)),
                 .. runtime.Select(property => new DependencyBumpChange($"{property.Holder} {train.From} -> {train.To} (.NET servicing of {train.Image})", property.Line))]);
            foreach (var version in moving) pass.MovedPackages.Add(version.PackageName);
            if (moving.Count > 0) pass.PackageEdits.Add(path);
            if (runtime.Count > 0) pass.PropertyEdits.Add(path);
        }

        return null;
    }

    /// <summary><c>dotnet-ef</c> in a tool manifest and on the <c>dotnet tool install|update</c> lines of a Dockerfile.</summary>
    private static string? AlignTool(Train train, Pass pass)
    {
        var declared = pass.Files.Paths.Order(StringComparer.Ordinal)
            .Select(path => (Path: path, Text: pass.Current(path)))
            .Select(file => (file.Path, file.Text, Versions: ToolVersions(file.Path, file.Text, train.From)))
            .Where(file => file.Versions.Count > 0)
            .ToList();
        if (declared.Count == 0 || !pass.Available(EfTool)) return null;
        foreach (var (path, text, versions) in declared)
        {
            var edited = string.Concat(Splice(text, versions, train.To));
            if (!ToolEditVerifies(path, text, edited, versions.Count, train)) return $"The edit of {EfTool} in '{path}' does not read back as {train.To} with the rest unchanged.";
            pass.Write(path, edited, [.. versions.Select(version => new DependencyBumpChange($"{EfTool} {train.From} -> {train.To} (.NET servicing of {train.Image})", version.Line))]);
        }

        pass.MovedPackages.Add(EfTool);
        return null;
    }

    private static string? AlignGlobalJson(Train train, Pass pass)
    {
        foreach (var path in pass.Files.Paths.Where(path => RepositoryFiles.NameOf(path).Equals(GlobalJson, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
        {
            var text = pass.Current(path);
            if (JsonManifest.ReadAt(text, ["sdk", "version"]) is not { } declaration || declaration.Value != train.From) continue;
            var edited = JsonManifest.Replace(text, [(declaration, train.To)], out var error);
            if (edited is null) return $"The servicing alignment of '{path}' to {train.To} was refused: {error}";
            pass.Write(path, edited, [new DependencyBumpChange($"sdk.version {train.From} -> {train.To} (.NET servicing of {train.Image})", declaration.Line)]);
        }

        return null;
    }

    /// <summary>Where <paramref name="text"/> pins <c>dotnet-ef</c> at <paramref name="version"/>: the <c>tools.dotnet-ef.version</c> of a tool
    /// manifest, or the <c>--version</c> of a <c>dotnet tool install|update dotnet-ef</c> line of a Dockerfile (on one line).</summary>
    private static List<ToolVersion> ToolVersions(string path, string text, string version)
    {
        if (RepositoryFiles.NameOf(path).Equals(ToolManifest, StringComparison.OrdinalIgnoreCase))
        {
            return JsonManifest.ReadAt(text, ["tools", EfTool, "version"]) is { Value: { } value, Escaped: false } declaration && value == version
                ? [new ToolVersion(CharOffset(text, declaration.Start), value.Length, declaration.Line)]
                : [];
        }

        if (ManifestCatalog.Classify(path) != ManifestKind.Dockerfile) return [];
        var found = new List<ToolVersion>();
        foreach (Match line in ToolInstallLine().Matches(text))
        {
            foreach (Match option in VersionOption().Matches(line.Value))
            {
                var value = option.Groups["v"];
                if (value.Value == version)
                    found.Add(new ToolVersion(line.Index + value.Index, value.Length, text.AsSpan(0, line.Index).Count('\n') + 1));
            }
        }

        return found;
    }

    private static IEnumerable<string> Splice(string text, List<ToolVersion> versions, string newVersion)
    {
        var cursor = 0;
        foreach (var version in versions.OrderBy(version => version.Start))
        {
            yield return text[cursor..version.Start];
            yield return newVersion;
            cursor = version.Start + version.Length;
        }

        yield return text[cursor..];
    }

    /// <summary>The edited text pins the tool at the new version where it pinned the old one, and a Dockerfile keeps every image as it was.</summary>
    private static bool ToolEditVerifies(string path, string original, string edited, int count, Train train)
    {
        if (ToolVersions(path, edited, train.To).Count != count || ToolVersions(path, edited, train.From).Count != 0) return false;
        if (ManifestCatalog.Classify(path) != ManifestKind.Dockerfile) return true;
        return DockerfileParser.Parse(original).Entries.Select(entry => (entry.Name, entry.Version))
            .SequenceEqual(DockerfileParser.Parse(edited).Entries.Select(entry => (entry.Name, entry.Version)));
    }

    /// <summary>The character offset of a UTF-8 byte offset of <paramref name="text"/> (a byte order mark is one character, three bytes).</summary>
    private static int CharOffset(string text, int byteOffset)
    {
        var bytes = 0;
        var index = 0;
        while (bytes < byteOffset && index < text.Length)
        {
            var rune = System.Text.Rune.GetRuneAt(text, index);
            bytes += rune.Utf8SequenceLength;
            index += rune.Utf16SequenceLength;
        }

        return index;
    }

    private static IEnumerable<string> MsBuildFiles(RepositoryFiles files) =>
        files.Paths.Where(path => NuGetProjectFiles.IsMsBuildFile(RepositoryFiles.NameOf(path))).Order(StringComparer.Ordinal);

    private static bool IsTrainPackage(string name) => TrainPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool IsRuntimeProperty(string name) => RuntimePropertySuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.Ordinal));

    private static (int Major, int Minor, int Patch, string Text)? ParseVersion(string version) =>
        PatchVersion().Match(version) is { Success: true } match
        && int.TryParse(match.Groups[1].ValueSpan, out var major) && int.TryParse(match.Groups[2].ValueSpan, out var minor)
        && int.TryParse(match.Groups[3].ValueSpan, out var patch)
            ? (major, minor, patch, $"{major}.{minor}.{patch}")
            : null;

    private sealed record ToolVersion(int Start, int Length, int Line);

    /// <summary>The edit set as it grows: the image's edits first, then each file the train moves, on top of what is already edited.</summary>
    private sealed class Pass(DependencyBumpResult image, RepositoryFiles files, DotnetServicingFeed? feed)
    {
        private readonly SortedDictionary<string, DependencyBumpFileEdit> _edits =
            new(image.Edits.ToDictionary(edit => edit.Path, StringComparer.Ordinal), StringComparer.Ordinal);

        private readonly SortedSet<string> _unpublished = new(StringComparer.OrdinalIgnoreCase);
        private readonly SortedSet<string> _unanswered = new(StringComparer.OrdinalIgnoreCase);
        private readonly SortedSet<string> _unchecked = new(StringComparer.OrdinalIgnoreCase);

        public RepositoryFiles Files => files;

        public SortedSet<string> MovedPackages { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> PackageEdits { get; } = [];

        public List<string> PropertyEdits { get; } = [];

        public string Current(string path) => _edits.TryGetValue(path, out var edit) ? edit.Content : files.Read(path)!;

        public DependencyBumpFileEdit Edit(string path) => _edits[path];

        public IReadOnlyList<DependencyBumpFileEdit> Edits() => [.. _edits.Values];

        public void Write(string path, string content, IReadOnlyList<DependencyBumpChange> changes) =>
            _edits[path] = new DependencyBumpFileEdit(path, content, _edits.TryGetValue(path, out var earlier) ? [.. earlier.Changes, .. changes] : changes);

        /// <summary>Whether nuget.org publishes <paramref name="name"/> at the target; what it does not, or did not say, is kept for the notice.</summary>
        public bool Available(string name)
        {
            if (feed is null)
            {
                _unchecked.Add(name);
                return false;
            }

            if (feed.Published.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
            (feed.Unanswered.Contains(name, StringComparer.OrdinalIgnoreCase) ? _unanswered : _unpublished).Add(name);
            return false;
        }

        /// <summary>What moved with the image and what did not, or null when the train had nothing to move.</summary>
        public string? Notice(Train train)
        {
            var parts = new List<string>();
            if (MovedPackages.Count > 0) parts.Add($"moved with the image: {string.Join(", ", MovedPackages)}.");
            if (PropertyEdits.Count > 0) parts.Add($"runtime properties moved in {string.Join(", ", PropertyEdits)}.");
            parts.AddRange(NotMoved(train));
            return parts.Count == 0 ? null : $".NET servicing {train.From} -> {train.To} ({train.Image}): {string.Join(" ", parts)}";
        }

        /// <summary>Only what stayed behind (unpublished, unanswered or unchecked on nuget.org), or null when everything moved.</summary>
        public string? LeftBehind(Train train)
        {
            var parts = NotMoved(train);
            return parts.Count == 0 ? null : $".NET servicing {train.From} -> {train.To} ({train.Image}): {string.Join(" ", parts)}";
        }

        private List<string> NotMoved(Train train)
        {
            var parts = new List<string>();
            if (_unpublished.Count > 0) parts.Add($"not moved, no {train.To} published on nuget.org: {string.Join(", ", _unpublished)}.");
            if (_unanswered.Count > 0) parts.Add($"not moved, nuget.org did not answer: {string.Join(", ", _unanswered)}.");
            if (_unchecked.Count > 0) parts.Add($"not moved, not checked on nuget.org: {string.Join(", ", _unchecked)}.");
            return parts;
        }
    }

    [GeneratedRegex(@"^(\d+)\.(\d+)\.(\d+)(?=$|[-@])", RegexOptions.CultureInvariant)]
    private static partial Regex PatchVersion();

    // One physical line that installs or updates the dotnet-ef tool.
    [GeneratedRegex(@"^[^\n]*\bdotnet[ \t]+tool[ \t]+(?:install|update)\b[^\n]*(?<![\w.\-])dotnet-ef(?![\w.\-])[^\n]*$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ToolInstallLine();

    [GeneratedRegex(@"--version[ \t=]+(?<v>\d+\.\d+\.\d+(?:-[0-9A-Za-z.\-]+)?)(?![\w.\-])", RegexOptions.CultureInvariant)]
    private static partial Regex VersionOption();
}
