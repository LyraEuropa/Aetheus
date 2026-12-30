// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Net.Http.Json;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services.Email;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Aetheus.Back.IntegrationTests.ServerMoveIntegrationTests;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// ALR-27 over the real HTTP pipeline and PostgreSQL: a container risk on a server declared a development workstation
/// sends no mail by any route (administrator notification, alert.triggered channel rule) and stays stored as an alert;
/// the same risk on an ordinary server is mailed, and so is the workstation's once the declaration is withdrawn. Only
/// the SMTP sender is replaced, by one that keeps the mails it is handed.
/// </summary>
public sealed class DockerRiskWorkstationMailHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const string ContainerName = "zz-al27-lab";
    private const string Metric = "DockerContainerRisk";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AContainerRisk_IsNotMailedFromADeclaredWorkstation_AndIsAgainOnceTheDeclarationIsWithdrawn()
    {
        var sender = new CapturingSender();
        await using var baseFactory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IEmailSender>(sender)));
        var (tenant, _) = await TwoOrganizationsAsync(baseFactory);
        var (deskId, deskBearer) = await InstallAsync(baseFactory, tenant.OrganizationId, "al27-desk");
        var (vpsId, vpsBearer) = await InstallAsync(baseFactory, tenant.OrganizationId, "al27-vps");
        await AddMailRuleAsync(factory);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        await DeclareAsync(admin, deskId, declared: true);
        await HeartbeatAsync(factory, deskId, deskBearer);

        Assert.Empty(sender.RiskMails());
        var silent = Assert.Single(await OccurrencesAsync(factory, deskId));
        Assert.Contains(ContainerName, silent.Message, StringComparison.Ordinal);
        Assert.Null(silent.NotifiedAt);
        var inbox = Assert.Single(await DeliveriesAsync(factory));
        Assert.Equal(NotificationDeliveryStatus.NotConfigured, inbox.Status);
        Assert.Contains("development workstation", inbox.ErrorMessage, StringComparison.Ordinal);

        await HeartbeatAsync(factory, vpsId, vpsBearer);

        var fromVps = sender.RiskMails();
        Assert.NotEmpty(fromVps);
        Assert.NotNull(Assert.Single(await OccurrencesAsync(factory, vpsId)).NotifiedAt);

        await DeclareAsync(admin, deskId, declared: false);
        await HeartbeatAsync(factory, deskId, deskBearer);

        Assert.Equal(2 * fromVps.Count, sender.RiskMails().Count);
        var occurrences = await OccurrencesAsync(factory, deskId);
        Assert.Equal(2, occurrences.Count);
        Assert.NotNull(occurrences[1].NotifiedAt);

        // Told once: another container changes the list, so this beat checks the risks again and raises nothing more. The
        // alerts are counted too: the notification interval would hold back the mail of an alert raised a second time.
        await HeartbeatAsync(factory, deskId, deskBearer, withAnotherContainer: true);
        Assert.Equal(2 * fromVps.Count, sender.RiskMails().Count);
        Assert.Equal(2, (await OccurrencesAsync(factory, deskId)).Count);
    }

    private static async Task DeclareAsync(HttpClient admin, int serverId, bool declared)
    {
        using var response = await admin.PostAsJsonAsync($"/api/servers/{serverId}/development-workstation",
            new UpdateDevelopmentWorkstationRequest { DevelopmentWorkstation = declared }, IntegrationJsonOptions.Default, Ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task HeartbeatAsync(
        WebApplicationFactory<Program> factory, int serverId, string bearer, bool withAnotherContainer = false)
    {
        using var agent = factory.CreateClient();
        IntegrationAuth.SetBearer(agent, bearer);
        var container = new DockerContainerDto
        {
            ContainerId = "0123456789ab",
            Name = ContainerName,
            Image = "alpine:3",
            State = "running",
            SecurityInspected = true,
            Risks = DockerContainerRisks.Privileged,
            ConfiguredMemoryLimitBytes = 256 * 1024 * 1024,
            ImageId = $"sha256:{new string('a', 64)}",
            CommandHash = new string('b', 64)
        };
        List<DockerContainerDto> containers = [container];
        if (withAnotherContainer)
            containers.Add(container with { ContainerId = "ba9876543210", Name = "zz-al27-other", Risks = DockerContainerRisks.None });
        using var response = await agent.PostAsJsonAsync($"/api/servers/{serverId}/heartbeat",
            new ServerHeartbeatDto { AgentVersion = "1.1.2400", Docker = new DockerDataDto { Containers = containers } },
            IntegrationJsonOptions.Default, Ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>An e-mail channel on <c>alert.triggered</c>: the second way out of a container risk.</summary>
    private static async Task AddMailRuleAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var notifications = scope.ServiceProvider.GetRequiredService<INotificationService>();
        var channel = await notifications.CreateChannelAsync(
            new CreateNotificationChannelRequest { Name = "zz-al27-mail", Type = NotificationChannelType.Email }, Ct);
        await notifications.CreateRuleAsync(
            new CreateNotificationRuleRequest { NotificationChannelId = channel.Id, EventType = "alert.triggered" }, Ct);
    }

    private static async Task<List<AlertOccurrence>> OccurrencesAsync(WebApplicationFactory<Program> factory, int serverId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AlertOccurrences.AsNoTracking()
            .Where(row => row.ServerId == serverId && row.Metric == Metric)
            .OrderBy(row => row.Id)
            .ToListAsync(Ct);
    }

    private static async Task<List<NotificationDelivery>> DeliveriesAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.NotificationDeliveries.AsNoTracking()
            .Where(row => row.EventType == "alert.triggered")
            .ToListAsync(Ct);
    }

    /// <summary>Accepts every mail and keeps it, in place of the SMTP server.</summary>
    private sealed class CapturingSender : IEmailSender
    {
        private readonly ConcurrentQueue<EmailMessage> _sent = new();

        public IReadOnlyList<EmailMessage> RiskMails() =>
            [.. _sent.Where(mail => mail.TextBody.Contains(ContainerName, StringComparison.Ordinal))];

        public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken ct = default)
        {
            _sent.Enqueue(message);
            return Task.FromResult(EmailSendResult.Sent("no-reply@example.org"));
        }

        public Task<IReadOnlyList<EmailSendResult>> SendBatchAsync(IReadOnlyList<EmailMessage> messages, CancellationToken ct = default)
        {
            foreach (var message in messages) _sent.Enqueue(message);
            return Task.FromResult<IReadOnlyList<EmailSendResult>>([.. messages.Select(_ => EmailSendResult.Sent("no-reply@example.org"))]);
        }
    }
}
