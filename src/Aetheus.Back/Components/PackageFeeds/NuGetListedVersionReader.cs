// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Back.Components.PackageFeeds;

/// <summary>
/// The latest stable version nuget.org lists. The flat container also names the versions withdrawn from the listing, so the
/// newest stable ones are checked one by one, newest first, against their registration leaf (a few hundred bytes with a
/// <c>listed</c> flag) until one is listed: one more request in the ordinary case. Same guarded "package-feeds" client as
/// <see cref="PackageVersionLister"/>, and an address built here only, always on nuget.org.
/// </summary>
internal sealed class NuGetListedVersionReader(
    IHttpClientFactory httpClientFactory,
    PackageVersionLister lister,
    ILogger logger,
    TimeProvider timeProvider)
{
    /// <summary>How many withdrawn versions in a row are passed over before the reading gives up without an answer.</summary>
    internal const int MaxVersionsChecked = 20;

    /// <summary>The longest one whole reading may take, list and leaves together: a request of a user waits for it.</summary>
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

    private const int MaxLeafBytes = 64 * 1024;

    public async Task<PackageResolveResult> ResolveLatestAsync(string packageName, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(TimeLimit, timeProvider);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            // An empty address is nuget.org.
            var published = await lister.ListAsync(PackageFeedType.NuGet, string.Empty, packageName, reading.Token).ConfigureAwait(false);
            return published.Outcome == PackageResolveOutcome.Resolved
                ? await FirstListedAsync(packageName, published.Versions, reading.Token).ConfigureAwait(false)
                : new PackageResolveResult(published.Outcome, null, null, published.RetryAfter);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException
                                              && !ct.IsCancellationRequested)
        {
            // Mandatory: a registry that does not answer, or not in time, is an outcome of the reading, not a failure of the caller.
            logger.LogWarning(exception, "Listing state of NuGet package {Package} could not be read", packageName);
            return new PackageResolveResult(PackageResolveOutcome.Error, null, null);
        }
    }

    private async Task<PackageResolveResult> FirstListedAsync(
        string packageName, IReadOnlyList<PublishedPackageVersion> published, CancellationToken ct)
    {
        // The flat container is in ascending order.
        var newestFirst = published.Select(item => item.Version)
            .Where(version => !version.Contains('-', StringComparison.Ordinal))
            .Reverse().ToList();
        foreach (var version in newestFirst.Take(MaxVersionsChecked))
        {
            var (settled, listed) = await ReadLeafAsync(packageName, version, ct).ConfigureAwait(false);
            if (settled is { } refusal) return refusal;
            if (listed) return new PackageResolveResult(PackageResolveOutcome.Resolved, version, null);
        }

        if (newestFirst.Count <= MaxVersionsChecked)
            return new PackageResolveResult(PackageResolveOutcome.NotFound, null, null);
        logger.LogWarning("The {Count} newest stable versions of NuGet package {Package} are all withdrawn: no version is read", MaxVersionsChecked, packageName);
        return new PackageResolveResult(PackageResolveOutcome.Error, null, null);
    }

    private async Task<(PackageResolveResult? Settled, bool Listed)> ReadLeafAsync(string packageName, string version, CancellationToken ct)
    {
        var url = $"{PackageRegistryDefaults.NuGet}/v3/registration5-gz-semver2/{Uri.EscapeDataString(packageName.ToLowerInvariant())}/{Uri.EscapeDataString(version.ToLowerInvariant())}.json";
        using var response = await httpClientFactory.CreateClient("package-feeds").GetAsync(url, ct).ConfigureAwait(false);
        if (RegistryResponses.EarlyOutcome(response, timeProvider) is { } early)
        {
            if (early.Outcome != PackageResolveOutcome.NotFound)
                return (new PackageResolveResult(early.Outcome, null, null, early.RetryAfter), false);

            // The flat container names this version but it has no leaf (published a moment ago, or nuget.org is out of step):
            // listed or not, nobody knows. The reading stops here without an answer, whatever the older versions say: one of
            // them given as the latest could be wrong, and "not published" would erase the version known before.
            logger.LogInformation("NuGet package {Package} {Version} has no registration leaf: its latest listed version is unknown for now", packageName, version);
            return (new PackageResolveResult(PackageResolveOutcome.Error, null, null), false);
        }

        var body = await GzipBody.DecompressAsync(
            await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false), MaxLeafBytes, ct).ConfigureAwait(false);
        using var leaf = JsonDocument.Parse(body);
        if (leaf.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("The registration leaf is not an object.");
        // Documented default: a leaf without the flag is a listed version.
        return (null, !leaf.RootElement.TryGetProperty("listed", out var flag) || flag.ValueKind != JsonValueKind.False);
    }
}
