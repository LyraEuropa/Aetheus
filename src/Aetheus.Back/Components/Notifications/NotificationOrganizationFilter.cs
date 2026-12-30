// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Linq.Expressions;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Notifications;

/// <summary>
/// The notifications of one organization (ORG25-1). A delivery has no owner of its own: its payload names the project
/// it is about (or several, for a digest), else the server. It belongs to the organization when it names one of its
/// projects; when it names no project, one of its servers; and to every organization when it names neither (a platform
/// event). Read from the payload at query time, so it follows a project or a server that changes organization.
/// The payload is searched for plain texts, never with a regular expression: PostgreSQL would run it, and the provider
/// cannot translate the overload that takes a time limit.
/// </summary>
internal static class NotificationOrganizationFilter
{
    private static readonly string[] NamesProject = NamesAny("ProjectId");
    private static readonly string[] NamesServer = NamesAny("ServerId");

    public static Expression<Func<NotificationDelivery, bool>> OwnedBy(
        IReadOnlyCollection<int> projectIds, IReadOnlyCollection<int> serverIds)
    {
        var namesProject = NamesProject;
        var namesServer = NamesServer;
        var ownProject = NamesOneOf("ProjectId", projectIds);
        var ownServer = NamesOneOf("ServerId", serverIds);
        return delivery => namesProject.Any(text => delivery.PayloadJson.Contains(text))
            ? ownProject.Any(text => delivery.PayloadJson.Contains(text))
            : !namesServer.Any(text => delivery.PayloadJson.Contains(text))
                || ownServer.Any(text => delivery.PayloadJson.Contains(text));
    }

    /// <summary>The beginnings of a <paramref name="property"/> that holds an id: a digit, where one without id holds null.</summary>
    private static string[] NamesAny(string property) =>
        [.. Enumerable.Range(0, 10).Select(digit => string.Create(CultureInfo.InvariantCulture, $"\"{property}\":{digit}"))];

    /// <summary>The <paramref name="property"/> with each of the ids, up to what ends a number in the payloads the
    /// serializer writes, so that 12 is not found in 123.</summary>
    private static string[] NamesOneOf(string property, IReadOnlyCollection<int> ids) =>
        [.. ids.SelectMany(id => new[] { ",", "}" }.Select(end => string.Create(CultureInfo.InvariantCulture, $"\"{property}\":{id}{end}")))];
}
