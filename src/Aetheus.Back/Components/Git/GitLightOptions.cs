// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Git;

public sealed record GitLightOptions
{
    public string RepositoriesPath { get; init; } = "./data/git-repos";
    public int MaintenanceIntervalHours { get; init; } = 24;

    /// <summary>The lowest and the highest <see cref="MaximumPushBytes"/>. The highest stays well under
    /// <see cref="GitSmartHttpRequestBody.MaximumRefusedPushBytes"/>, over which Kestrel answers before Aetheus.</summary>
    internal const long LowestMaximumPushBytes = 1024 * 1024;
    internal const long HighestMaximumPushBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>The most one push may hold, brought back between 1 MiB and 4 GiB. Raising it over the default also
    /// takes raising Apache's <c>LimitRequestBody</c> in front of the API.</summary>
    public long MaximumPushBytes
    {
        get;
        init => field = Math.Clamp(value, LowestMaximumPushBytes, HighestMaximumPushBytes);
    } = GitSmartHttpRequestBody.MaximumPushBytes;

    /// <summary>
    /// Host names an external repository may resolve to a private or loopback address for (a forge on
    /// the operator's own network). Every other host must resolve to public addresses only, so a
    /// project writer cannot point a mirror at an internal service (SSRF). Empty by default; set by the
    /// operator, for example <c>GitLight__AllowedInternalHosts__0=gitea.lan</c>.
    /// </summary>
    public IReadOnlyList<string> AllowedInternalHosts { get; init; } = [];
}
