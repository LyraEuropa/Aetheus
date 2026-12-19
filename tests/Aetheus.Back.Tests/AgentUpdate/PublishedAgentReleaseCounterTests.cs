// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Extensions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static Aetheus.Back.Tests.AgentReleaseTestKit;

namespace Aetheus.Back.Tests.AgentUpdate;

/// <summary>The agent counts its own releases (ADR-062): the two agent pipelines number the next release one
/// past the highest version of the series already published, adopted or not, whatever the backend serves. The
/// counter reads real artifact zips; only the artifact store behind them is the in-memory fake the catalog
/// tests use.</summary>
public sealed class PublishedAgentReleaseCounterTests
{
    private static readonly AgentReleaseSeries Series = AgentReleaseCatalog.AgentSeries();
    private static readonly string S = Series.ToString();
    private static readonly string NextMinor = new AgentReleaseSeries(Series.Major, Series.Minor + 1).ToString();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeAgentReleaseStore _store = new();
    private readonly PublishedAgentReleaseCounter _counter = new();

    [Fact]
    public async Task NothingPublished_HasNoLatestVersion()
    {
        Assert.Null(await _counter.LatestAsync(_store, Series, Ct));
    }

    [Fact]
    public async Task TheHighestVersionOfTheSeries_IsTheLatest_WhateverThePublicationOrder_AndOtherSeriesAreIgnored()
    {
        _store.Add(1, Commit, Release($"{S}.12", LinuxArchive($"{S}.12")));
        _store.Add(2, Commit, Release($"{S}.9", LinuxArchive($"{S}.9")));
        _store.Add(3, Commit, Release($"{NextMinor}.40", LinuxArchive($"{NextMinor}.40")));

        Assert.Equal($"{S}.12", (await _counter.LatestAsync(_store, Series, Ct))?.ToNormalizedString());
        Assert.Equal($"{NextMinor}.40", (await _counter.LatestAsync(_store, new AgentReleaseSeries(Series.Major, Series.Minor + 1), Ct))?.ToNormalizedString());
        Assert.Null(await _counter.LatestAsync(_store, new AgentReleaseSeries(Series.Major + 1, Series.Minor), Ct));
    }

    [Fact]
    public async Task AReleaseTheCatalogRefuses_StillOwnsItsNumber()
    {
        // Unsigned, outside the protocol window of this backend, and naming another commit than its run:
        // none of them is adoptable, all of them are published.
        _store.Add(1, Commit, Release($"{S}.5", LinuxArchive($"{S}.5"), unsigned: true));
        _store.Add(2, Commit, Release($"{S}.6", LinuxArchive($"{S}.6"), minimumSupportedProtocol: AgentProtocol.CurrentVersion + 1));
        _store.Add(3, new string('b', 40), Release($"{S}.7", LinuxArchive($"{S}.7")));

        Assert.Equal($"{S}.7", (await _counter.LatestAsync(_store, Series, Ct))?.ToNormalizedString());
    }

    [Fact]
    public async Task AnArtifactThatIsNotAnAgentRelease_OwnsNoNumber_AndStopsNoOtherOne()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.AddRaw(2, Commit, Zip(("something-else.txt", Encoding.UTF8.GetBytes("not a release"))));
        _store.AddRaw(3, Commit, Zip((
            PublishedAgentReleaseArchive.Folder + PublishedAgentReleaseArchive.ManifestName, Encoding.UTF8.GetBytes("{ not json"))));

        Assert.Equal($"{S}.3", (await _counter.LatestAsync(_store, Series, Ct))?.ToNormalizedString());
    }

    [Fact]
    public async Task AnUnreadableArtifact_FailsTheCount_ItIsNeverSkipped()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.Add(2, Commit, Release($"{S}.4", LinuxArchive($"{S}.4")));
        _store.FailOpen(2, new IOException("disk error"));

        // Skipping 2 would answer 3 and number the next release 4, a number already published.
        await Assert.ThrowsAsync<IOException>(() => _counter.LatestAsync(_store, Series, Ct));

        _store.Heal(2);
        Assert.Equal($"{S}.4", (await _counter.LatestAsync(_store, Series, Ct))?.ToNormalizedString());
    }

    [Fact]
    public async Task AnArtifactThatLeavesTheListing_FreesItsNumber()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.Add(2, Commit, Release($"{S}.4", LinuxArchive($"{S}.4")));
        Assert.Equal($"{S}.4", (await _counter.LatestAsync(_store, Series, Ct))?.ToNormalizedString());

        _store.Remove(2);

        Assert.Equal($"{S}.3", (await _counter.LatestAsync(_store, Series, Ct))?.ToNormalizedString());
    }

    [Fact]
    public async Task TheEndpoint_AnswersTheSeriesAndTheLatestVersionAsJson()
    {
        _store.Add(1, Commit, Release($"{S}.7", LinuxArchive($"{S}.7")));
        _store.Add(2, Commit, Release($"{S}.11", LinuxArchive($"{S}.11"), unsigned: true));

        var result = await AgentDownloadsExtensions.ReleaseCounterAsync(_counter, _store, null, Ct);

        var (status, body) = await Execute(result);
        Assert.Equal(200, status);
        Assert.Equal($$"""{"series":"{{S}}","latestPublishedVersion":"{{S}}.11"}""", body);
    }

    [Fact]
    public async Task TheEndpoint_Answers404_WhenNothingOfTheSeriesIsPublished()
    {
        _store.Add(1, Commit, Release($"{NextMinor}.2", LinuxArchive($"{NextMinor}.2")));

        var result = await AgentDownloadsExtensions.ReleaseCounterAsync(_counter, _store, null, Ct);

        var (status, _) = await Execute(result);
        Assert.Equal(404, status);
    }

    [Fact]
    public async Task TheEndpoint_CountsTheSeriesTheCallerNames_NotOnlyTheBackendOne()
    {
        _store.Add(1, Commit, Release($"{S}.7", LinuxArchive($"{S}.7")));
        _store.Add(2, Commit, Release($"{NextMinor}.3", LinuxArchive($"{NextMinor}.3")));

        var (status, body) = await Execute(await AgentDownloadsExtensions.ReleaseCounterAsync(_counter, _store, NextMinor, Ct));

        Assert.Equal(200, status);
        Assert.Equal($$"""{"series":"{{NextMinor}}","latestPublishedVersion":"{{NextMinor}}.3"}""", body);
    }

    [Theory]
    [InlineData("x.y")]
    [InlineData("1")]
    [InlineData("1.7.3.4")]
    [InlineData("1.-7")]
    public async Task TheEndpoint_Refuses_AMalformedSeries(string series)
    {
        var (status, _) = await Execute(await AgentDownloadsExtensions.ReleaseCounterAsync(_counter, _store, series, Ct));

        Assert.Equal(400, status);
    }

    private static async Task<(int Status, string Body)> Execute(IResult result)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider()
        };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync(Ct));
    }
}
