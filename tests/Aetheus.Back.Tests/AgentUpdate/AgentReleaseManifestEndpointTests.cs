// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Extensions;
using Microsoft.AspNetCore.Http.HttpResults;
using NSubstitute;

namespace Aetheus.Back.Tests.AgentUpdate;

/// <summary>Before a release is adopted the catalog holds a 0.0.0 placeholder; the public manifest must
/// say "no release" with the reason instead of serving that placeholder as a release (ADR-062).</summary>
public sealed class AgentReleaseManifestEndpointTests
{
    [Fact]
    public void NoAdoptedRelease_Answers404WithTheReason()
    {
        var releases = Substitute.For<IAgentReleaseCatalog>();
        releases.IsAvailable.Returns(false);
        releases.Current.Returns(new AgentReleaseManifestDto { SoftwareVersion = "0.0.0", Commit = "unpublished" });

        var result = Assert.IsType<ProblemHttpResult>(AgentDownloadsExtensions.ReleaseManifest(releases));

        Assert.Equal(404, result.StatusCode);
        Assert.Contains("aetheus-agent", result.ProblemDetails.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAdoptedRelease_IsServedAsJson()
    {
        var manifest = new AgentReleaseManifestDto { SoftwareVersion = "1.7.12", Commit = new string('a', 40) };
        var releases = Substitute.For<IAgentReleaseCatalog>();
        releases.IsAvailable.Returns(true);
        releases.Current.Returns(manifest);

        var result = Assert.IsType<JsonHttpResult<AgentReleaseManifestDto>>(AgentDownloadsExtensions.ReleaseManifest(releases));

        Assert.Same(manifest, result.Value);
    }
}
