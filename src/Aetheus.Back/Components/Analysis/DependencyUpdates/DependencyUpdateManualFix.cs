// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis.DependencyBump;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>
/// O-23: the exact edit to make by hand when Aetheus cannot move a vulnerable dependency itself, as the manual notification gives it
/// (<see cref="DependencyUpdateNotices.ManualAsync"/>). The bump's own instruction wins when it gave one (it read the files); otherwise the
/// line is derived from the ecosystem and the file the inventory found the package in. A pure function.
/// </summary>
internal static class DependencyUpdateManualFix
{
    public static string For(
        string ecosystem, string package, string fromVersion, string? target, string sourcePath, string advisory, string? bumpFix = null)
    {
        if (string.IsNullOrEmpty(target))
            return $"No version of {package} fixes {advisory} yet: Aetheus checks again at every pass and moves {package} {fromVersion} as soon as one is "
                   + $"published. Until then, apply the workaround the advisory gives, or replace or remove {package} if the risk cannot wait.";
        if (!string.IsNullOrWhiteSpace(bumpFix)) return bumpFix;
        var file = RepositoryFiles.NameOf(sourcePath);
        return ecosystem switch
        {
            "NuGet" when file.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase) =>
                $"In {sourcePath}: {NuGetTransitivePin.CentralLine(package, target)}, then dotnet restore --force-evaluate.",
            "NuGet" when NuGetProjectFiles.IsProjectFile(file) =>
                $"In {sourcePath}: {NuGetTransitivePin.ReferenceLine(package, target)}, then dotnet restore --force-evaluate.",
            "NuGet" => NuGetTransitivePin.ManualFix(package, target),
            "npm" => $"In the package.json beside {sourcePath}: \"{package}\": \"^{target}\" where it is required, or, when another package pulls it, "
                     + $"\"overrides\": {{ \"{package}\": \"{target}\" }}; then npm install.",
            "Packagist" => $"Beside {sourcePath}: composer update {package} --with-dependencies, after raising its requirement to ^{target} in composer.json.",
            "docker" => $"In {sourcePath}: FROM {package}:{target}.",
            _ => $"Move {package} from {fromVersion} to {target} where {sourcePath} pins it."
        };
    }
}
