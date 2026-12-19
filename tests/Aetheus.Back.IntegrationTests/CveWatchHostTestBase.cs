// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.VulnerabilityWatch;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Shared.Components.Notifications;
using Aetheus.Shared.Components.VulnerabilityWatch;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// What the host system CVE tests share (R-41): servers attached to projects, Ubuntu advisories stored in the feed, findings
/// stored directly or computed by the real <see cref="ServerHostVulnerabilityService"/> from an agent's report, whose event
/// reaches the real announcement as the host wires it. Only the delivery of the notification event is recorded.
/// </summary>
public abstract class CveWatchHostTestBase(PostgresFixture fixture) : CveWatchTestBase(fixture)
{
    protected const string Noble = "Ubuntu:24.04:LTS";

    private int _advisoryStamp;

    protected List<JsonElement> Events() =>
        [.. Sent.Where(sent => sent.EventType == NotificationEventTypes.CveDetected).Select(sent => JsonDocument.Parse(sent.Json).RootElement.Clone())];

    protected async Task<int> SeedServerAsync(int organizationId, string name, int? projectId)
    {
        await using var db = NewContext();
        var server = new Server { Name = name, Hostname = $"{name}.local", OrganizationId = organizationId };
        db.Servers.Add(server);
        await db.SaveChangesAsync(Ct);
        if (projectId is { } id)
        {
            db.ProjectServers.Add(new ProjectServer
            {
                ProjectId = id,
                ServerId = server.Id,
                Type = ProjectServerType.ExternalHost,
                DisplayName = name,
                Host = $"{name}.local"
            });
            await db.SaveChangesAsync(Ct);
        }

        return server.Id;
    }

    /// <summary>An Ubuntu Noble advisory on one source package, fixed at <paramref name="fix"/>, with its severity as published
    /// (or not), exploited when <paramref name="kev"/>.</summary>
    protected async Task AddHostAdvisoryAsync(string externalId, string package, string fix, AnalysisSeverity severity, bool published = true, bool kev = false)
    {
        await using var db = NewContext();
        db.VulnerabilityAdvisories.Add(new VulnerabilityAdvisory
        {
            Source = "UBUNTU",
            ExternalId = externalId,
            PrimaryCveId = "CVE-2099-" + (++_advisoryStamp).ToString("0000", System.Globalization.CultureInfo.InvariantCulture),
            Severity = severity,
            SeverityPublished = published,
            ModifiedAt = Clock.GetUtcNow().UtcDateTime,
            KevAddedAt = kev ? Clock.GetUtcNow().UtcDateTime : null,
            AffectedPackages =
            [
                new VulnerabilityAffectedPackage
                {
                    Ecosystem = Noble,
                    PackageName = package,
                    RangesJson = $$"""[{"type":"ECOSYSTEM","events":[{"introduced":"0"},{"fixed":"{{fix}}"}]}]""",
                    FixedVersion = fix
                }
            ]
        });
        await db.SaveChangesAsync(Ct);
    }

    protected async Task<long> AddFindingAsync(int serverId, string advisoryExternalId, string package, string? fix)
    {
        await using var db = NewContext();
        var advisory = await db.VulnerabilityAdvisories.SingleAsync(row => row.ExternalId == advisoryExternalId, Ct);
        var finding = new ServerVulnerabilityFinding
        {
            ServerId = serverId,
            AdvisoryId = advisory.Id,
            Ecosystem = Noble,
            PackageName = package,
            BinaryPackages = package,
            InstalledVersion = "1.0-1ubuntu1",
            FixedVersion = fix,
            Status = VulnerabilityMatchStatus.Affected,
            FirstMatchedAt = Clock.GetUtcNow().UtcDateTime
        };
        db.ServerVulnerabilityFindings.Add(finding);
        await db.SaveChangesAsync(Ct);
        return finding.Id;
    }

    protected async Task<DateTime?> NotifiedAtAsync(long findingId)
    {
        await using var db = NewContext();
        return (await db.ServerVulnerabilityFindings.AsNoTracking().SingleAsync(row => row.Id == findingId, Ct)).NotifiedAt;
    }

    protected async Task<List<ServerVulnerabilityFinding>> HostFindingsAsync(int serverId)
    {
        await using var db = NewContext();
        return await db.ServerVulnerabilityFindings.AsNoTracking().Where(row => row.ServerId == serverId).OrderBy(row => row.Id).ToListAsync(Ct);
    }

    /// <summary>
    /// One host pass as the host runs it: the agent reports these source packages (name, version) on Ubuntu 24.04, the real
    /// service stores the inventory and computes the findings, then raises its event, whose handler is the real announcement.
    /// A new service and context each time, as after a restart.
    /// </summary>
    protected async Task HostPassAsync(int serverId, params (string Name, string Version)[] packages)
    {
        await using var db = NewContext();
        var handlers = new ServiceCollection()
            .AddSingleton<IDomainEventHandler<ServerHostFindingsChangedEvent>>(new CveWatchAnnouncement(
                new CveWatchAnnouncementRepository(db), new CveWatchHostAnnouncementRepository(db), NewNotifications(), Clock,
                NullLogger<CveWatchAnnouncement>.Instance))
            .BuildServiceProvider();
        var dispatcher = new DomainEventDispatcher(handlers, Substitute.For<IBackgroundTaskQueue>(), NullLogger<DomainEventDispatcher>.Instance);
        var service = new ServerHostVulnerabilityService(
            new ServerHostVulnerabilityRepository(db),
            Microsoft.Extensions.Options.Options.Create(new VulnerabilityWatchOptions { Ecosystems = ["Ubuntu"] }),
            Clock, NullLogger<ServerHostVulnerabilityService>.Instance, Substitute.For<IEntityChangeNotifier>(), dispatcher);
        Assert.True(await service.ReportAsync(serverId, new HostPackageInventoryReportDto
        {
            OsId = "ubuntu",
            OsVersionId = "24.04",
            OsVersion = "24.04.1 LTS (Noble Numbat)",
            OsPrettyName = "Ubuntu 24.04.1 LTS",
            Packages = [.. packages.Select(package => new HostPackageDto { Name = package.Name, Version = package.Version, SourceName = package.Name })]
        }, Ct));
        await service.MatchServerAsync(serverId, Ct);
    }

    protected static JsonElement ServerSection(JsonElement payload) => Assert.Single(payload.GetProperty("Servers").EnumerateArray());
}
