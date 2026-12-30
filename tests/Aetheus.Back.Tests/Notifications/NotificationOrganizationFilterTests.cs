// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Notifications;

/// <summary>ORG25-1: which notifications belong to an organization, read from their payload.</summary>
public sealed class NotificationOrganizationFilterTests
{
    private static readonly int[] Projects = [12, 7];
    private static readonly int[] Servers = [5];

    public static TheoryData<string, bool> Payloads => new()
    {
        { """{"ProjectId":12,"Status":"Failed"}""", true },
        { """{"Status":"Failed","ProjectId":12}""", true },
        { """{"ProjectId":1,"Status":"Failed"}""", false },
        { """{"ProjectId":123,"Status":"Failed"}""", false },
        { """{"ProjectId":112}""", false },
        // A digest belongs to the organization as soon as one of its projects does.
        { """{"Digest":true,"Projects":[{"ProjectId":99,"Severity":"High"},{"ProjectId":7,"Severity":"High"}]}""", true },
        { """{"Digest":true,"Projects":[{"ProjectId":99},{"ProjectId":98}]}""", false },
        // The project decides before the server.
        { """{"ProjectId":99,"ServerId":5}""", false },
        { """{"ProjectId":12,"ServerId":99}""", true },
        { """{"ProjectId":null,"ServerId":5}""", true },
        { """{"ProjectId":null,"ServerId":99}""", false },
        { """{"ServerId":55}""", false },
        // Neither a project nor a server: a platform event, for every organization.
        { """{"ProjectId":null,"ServerId":null}""", true },
        { """{"test":true}""", true },
        { "", true },
    };

    [Theory]
    [MemberData(nameof(Payloads))]
    public void ADelivery_BelongsToTheOrganization_ByItsProjectsThenItsServer(string payload, bool owned) =>
        Assert.Equal(owned, IsOwned(payload, Projects, Servers));

    [Theory]
    [InlineData("""{"ProjectId":12}""", false)]
    [InlineData("""{"ProjectId":0}""", false)]
    [InlineData("""{"ServerId":5}""", false)]
    [InlineData("""{"test":true}""", true)]
    public void AnOrganizationWithoutProjectOrServer_HasThePlatformEventsOnly(string payload, bool owned) =>
        Assert.Equal(owned, IsOwned(payload, [], []));

    [Fact]
    public void TheFilter_RunsNoRegularExpression_AndIsWrittenInSql()
    {
        // Provider only builds the SQL: no connection is opened.
        using var postgres = Postgres();

        var sql = postgres.NotificationDeliveries
            .Where(NotificationOrganizationFilter.OwnedBy(Projects, Servers)).ToQueryString();

        Assert.Contains("\"PayloadJson\"", sql, StringComparison.Ordinal);
        Assert.DoesNotContain(" ~ ", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("regexp", sql, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Why the filter has no regular expression instead of one with a time limit: PostgreSQL would run it, and
    /// the provider refuses the overload that takes the limit.</summary>
    [Fact]
    public void ARegularExpressionWithATimeLimit_CannotBeWrittenInSql()
    {
        using var postgres = Postgres();
        var limit = TimeSpan.FromSeconds(1);

        Assert.Throws<InvalidOperationException>(() => postgres.NotificationDeliveries
            .Where(delivery => Regex.IsMatch(delivery.PayloadJson, "\"ProjectId\":[0-9]", RegexOptions.None, limit))
            .ToQueryString());
    }

    private static bool IsOwned(string payload, int[] projectIds, int[] serverIds) =>
        NotificationOrganizationFilter.OwnedBy(projectIds, serverIds).Compile()(new NotificationDelivery { PayloadJson = payload });

    private static AppDbContext Postgres() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options);
}
