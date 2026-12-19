// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Xml.Linq;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// The optional-observability example restores the packages the nightly builds from this checkout, at the versions its
/// manifest names. When a package's version moves and the manifest does not follow, the restore resolves the newer
/// local package and fails with NU1601 as an error: nightly 4618 (Aetheus.WebAnalytics 1.3.1 asked, 1.5.0 built) and
/// R-53 before it (Aetheus.Telemetry 1.3.1 asked, 1.3.2 built). The manifest and the example's default versions follow
/// each package's own version.
/// </summary>
public sealed class OptionalObservabilityExampleVersionAuditTests
{
    private static readonly string Root = RepositoryScan.Root;

    [Theory]
    [InlineData("Aetheus.Telemetry", "src/Aetheus.Telemetry/Aetheus.Telemetry.csproj", "AetheusTelemetryVersion")]
    [InlineData("Aetheus.WebAnalytics", "src/Aetheus.WebAnalytics/Aetheus.WebAnalytics.csproj", "AetheusWebAnalyticsVersion")]
    public void ExampleAsksForTheVersionThisCheckoutBuilds(string packageId, string packageProject, string versionProperty)
    {
        var built = XDocument.Load(Path.Combine(Root, packageProject)).Descendants("Version").Single().Value;

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "examples", "optional-observability", "aetheus.integrations.json")));
        var asked = manifest.RootElement.GetProperty("packages").EnumerateArray()
            .Single(p => p.GetProperty("id").GetString() == packageId).GetProperty("version").GetString();
        var exampleDefault = XDocument.Load(Path.Combine(Root, "examples", "optional-observability", "OptionalObservabilityExample.csproj"))
            .Descendants(versionProperty).Single().Value;

        Assert.Equal(built, asked);
        Assert.Equal(built, exampleDefault);
    }
}
