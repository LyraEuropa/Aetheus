// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Xml.Linq;

namespace Aetheus.Back.Components.Inventory;

/// <summary><c>packages.lock.json</c> states every package; the project files only the direct ones.</summary>
internal static class DotnetManifestParser
{
    private const string ProjectReference = "Project";
    private const string DirectReference = "Direct";
    private const string TransitivePinning = "CentralPackageTransitivePinningEnabled";
    internal const string ReferenceItem = "PackageReference";
    internal const string CentralVersionItem = "PackageVersion";
    private const string DownloadItem = "PackageDownload";

    /// <summary>One entry per framework and runtime target; a project reference is not a package.</summary>
    public static List<InventoryEntry> ParseLock(byte[] content)
    {
        using var document = JsonDocument.Parse(content, ManifestJson.Options);
        var entries = new List<InventoryEntry>();
        if (!document.RootElement.TryGetProperty("dependencies", out var targets)) return entries;
        foreach (var target in targets.EnumerateObject())
        {
            foreach (var package in target.Value.EnumerateObject())
            {
                var type = ManifestJson.Text(package.Value, "type");
                var version = ManifestJson.Text(package.Value, "resolved");
                if (type != ProjectReference && !string.IsNullOrEmpty(version))
                    entries.Add(new InventoryEntry(InventoryEcosystems.NuGet, package.Name, version, type == DirectReference));
            }
        }

        return entries;
    }

    /// <summary>
    /// R14-2 seventh verification: whether a lock file leaves something out. No <c>dependencies</c> object, or a package (not a project
    /// reference) without a <c>resolved</c> version, states no version for what its project restores: a lock that says nothing of a
    /// package never says it is fixed.
    /// </summary>
    public static bool IsIncompleteLock(byte[] content)
    {
        using var document = JsonDocument.Parse(content, ManifestJson.Options);
        if (!document.RootElement.TryGetProperty("dependencies", out var targets) || targets.ValueKind != JsonValueKind.Object) return true;
        return targets.EnumerateObject().Any(target => target.Value.ValueKind != JsonValueKind.Object
            || target.Value.EnumerateObject().Any(package => ManifestJson.Text(package.Value, "type") != ProjectReference
                                                             && string.IsNullOrEmpty(ManifestJson.Text(package.Value, "resolved"))));
    }

    /// <summary>The central version of each package named by a single NuGet id (see <see cref="UnresolvedNames"/> for the others).</summary>
    public static Dictionary<string, string> ParseCentralVersions(string xml)
    {
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in SafeXml.Load(xml).Descendants().Where(element => MsBuildXml.Is(element, CentralVersionItem)))
        {
            var name = PackageId(item);
            var version = Attribute(item, "Version");
            if (name is not null && version is not null) versions[name] = version;
        }

        return versions;
    }

    /// <summary>
    /// Whether the file turns on <c>CentralPackageTransitivePinningEnabled</c>: a <c>PackageVersion</c> then also pins a package that only
    /// comes in through another one, which no project file names and no lock file states. As in MSBuild, the last value set wins. The
    /// inventory does not evaluate MSBuild conditions (no other manifest value it reads is conditional either): a value under a
    /// <c>Condition</c>, on the property or on an enclosing group, may or may not apply, so from there on pinning counts as not on, and
    /// no pin is inventoried as if it were restored.
    /// </summary>
    public static bool TransitivePinningEnabled(string xml) => IsOn(SafeXml.Load(xml), TransitivePinning);

    /// <summary>
    /// R14-2 verification: every central pin of the file named by a single NuGet id, in file order and without merging (two conditional
    /// <c>PackageVersion</c> of one package are two versions that may be restored). They are inventoried so that the watch sees them; they
    /// never prove what a project restores (decision 2026-12-14: only lock files do).
    /// </summary>
    public static List<(string Name, string Version)> ParseTransitivePins(string xml)
    {
        var pins = new List<(string Name, string Version)>();
        foreach (var item in SafeXml.Load(xml).Descendants().Where(element => MsBuildXml.Is(element, CentralVersionItem)))
        {
            var name = PackageId(item);
            var version = Attribute(item, "Version");
            if (name is not null && version is not null && IsConcreteVersion(version)) pins.Add((name, version));
        }

        return pins;
    }

    /// <summary>
    /// R14-2 fifth verification: how many <paramref name="item"/> (<c>PackageReference</c>, <c>PackageVersion</c>) of the file name their
    /// package by something else than a single NuGet id (letters, digits, <c>_</c>, <c>.</c> and <c>-</c>, surrounding spaces aside): a
    /// property (<c>$(Pkg)</c>), a list (<c>A;B</c>), a wildcard. What it names is not known, so it is counted, never guessed.
    /// </summary>
    public static int UnresolvedNames(string xml, string item) =>
        SafeXml.Load(xml).Descendants()
            .Count(element => MsBuildXml.Is(element, item) && RawName(element) is { } raw && !IsPackageId(raw.Trim()));

    /// <summary>R14-2 r14c: whether the file has a <c>PackageDownload</c> item (any case, conditional or not). NuGet downloads its package
    /// at restore but never writes it in <c>packages.lock.json</c> (proved with NuGet of SDK 11.0.101), unlike a
    /// <c>GlobalPackageReference</c>, which the lock states as a direct package.</summary>
    public static bool DownloadsPackages(string xml) => SafeXml.Load(xml).Descendants().Any(element => MsBuildXml.Is(element, DownloadItem));

    /// <summary>As in MSBuild, the last value set wins; a value under a <c>Condition</c> (on the property or on an enclosing group) may or may
    /// not apply, so from there on the property counts as not on.</summary>
    private static bool IsOn(XDocument document, string property)
    {
        var enabled = false;
        foreach (var element in document.Descendants().Where(element => MsBuildXml.Is(element, property)))
            enabled = !IsConditional(element) && string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        return enabled;
    }

    private static string? RawName(XElement item) => Attribute(item, "Include") ?? Attribute(item, "Update");

    /// <summary>The package the item names, when it is a single NuGet id; null otherwise.</summary>
    private static string? PackageId(XElement item) => RawName(item)?.Trim() is { } name && IsPackageId(name) ? name : null;

    private static bool IsPackageId(string name) =>
        name.Length > 0 && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-');

    private static bool IsConditional(XElement element) => element.AncestorsAndSelf().Any(node => MsBuildXml.Attribute(node, "Condition") is not null);

    /// <summary>Whether a central version is a version of a package (a property or a floating range is not).</summary>
    public static bool IsConcreteVersion(string version) =>
        !string.IsNullOrEmpty(version) && version.IndexOfAny(['$', '*', '[', '(', ',']) < 0;

    /// <summary>A version that is a property or a floating range is not a version of a package: counted, not guessed.</summary>
    public static (List<InventoryEntry> Entries, int Unresolved) ParseProject(string xml, IReadOnlyDictionary<string, string> central)
    {
        var entries = new List<InventoryEntry>();
        var unresolved = 0;
        foreach (var reference in SafeXml.Load(xml).Descendants().Where(element => MsBuildXml.Is(element, ReferenceItem)))
        {
            // A name that is not a single NuGet id is counted apart (UnresolvedNames).
            if (PackageId(reference) is not { } name) continue;
            var version = Attribute(reference, "Version") ?? Attribute(reference, "VersionOverride");
            if (version is null) central.TryGetValue(name, out version);
            if (version is null || !IsConcreteVersion(version)) unresolved++;
            else entries.Add(new InventoryEntry(InventoryEcosystems.NuGet, name, version, IsDirect: true));
        }

        return (entries, unresolved);
    }

    public static InventoryEntry? ParseGlobalJson(byte[] content)
    {
        using var document = JsonDocument.Parse(content, ManifestJson.Options);
        var version = document.RootElement.TryGetProperty("sdk", out var sdk) ? ManifestJson.Text(sdk, "version") : null;
        return string.IsNullOrEmpty(version)
            ? null
            : new InventoryEntry(InventoryEcosystems.Runtime, "dotnet", version, IsDirect: true, ProjectInventoryItemKind.Runtime);
    }

    private static string? Attribute(XElement element, string name) =>
        MsBuildXml.Attribute(element, name)?.Value ?? MsBuildXml.Child(element, name)?.Value;
}

internal static class ManifestJson
{
    /// <summary>Hand-written manifests carry comments and trailing commas that their own tools accept.</summary>
    public static readonly JsonDocumentOptions Options = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
