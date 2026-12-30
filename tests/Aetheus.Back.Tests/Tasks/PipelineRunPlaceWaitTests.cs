// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Tasks;

namespace Aetheus.Back.Tests.Tasks;

/// <summary>D21-27: the sentence the claim records on a held run is read back, whole, by the page that translates it.</summary>
public sealed class PipelineRunPlaceWaitTests
{
    [Fact]
    public void TheLimit_IsReadBack()
    {
        var reason = PipelineRunPlaceWait.ForLimit("it's vps", 3);

        Assert.True(PipelineRunPlaceWait.TryParseLimit(reason, out var server, out var limit));
        Assert.Equal(("it's vps", 3), (server, limit));
        Assert.False(PipelineRunPlaceWait.TryParseDeployment(reason, out _, out _, out _));
    }

    [Fact]
    public void TheDeployment_IsReadBack_WithANumberSignInItsName()
    {
        var reason = PipelineRunPlaceWait.ForDeployment("vps", "deploy #2 prod", 41);

        Assert.True(PipelineRunPlaceWait.TryParseDeployment(reason, out var server, out var pipeline, out var number));
        Assert.Equal(("vps", "deploy #2 prod", 41), (server, pipeline, number));
        Assert.False(PipelineRunPlaceWait.TryParseLimit(reason, out _, out _));
    }

    [Fact]
    public void AReason_BelongsToItsOwnServerOnly()
    {
        Assert.True(PipelineRunPlaceWait.IsFor(PipelineRunPlaceWait.ForLimit("vps-1", 1), "vps-1"));
        Assert.False(PipelineRunPlaceWait.IsFor(PipelineRunPlaceWait.ForLimit("vps-10", 1), "vps-1"));
        Assert.False(PipelineRunPlaceWait.IsPlaceWait("Stage 'Build' waits for a configured pipeline runner to come back online."));
        Assert.False(PipelineRunPlaceWait.IsPlaceWait(null));
    }
}
