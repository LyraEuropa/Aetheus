// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Aetheus.Back.Services.Email;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.Tests;

/// <summary>
/// Recette R-64 (2026-11-24): the whole site works without any mail server. The test host carries no SMTP setting
/// and no managed mail domain: it starts, answers, and the real sender (real resolver over the empty database) reports
/// "not configured" instead of throwing to whatever wanted to send a mail.
/// </summary>
public sealed class EmailWithoutSmtpStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheHostStartsWithoutAnySmtpSetting_AndAMailIsReportedNotSent_NeverThrown()
    {
        await using var factory = new CustomWebApplicationFactory();
        using var client = factory.CreateClient();

        using var live = await client.GetAsync(new Uri("/health/live", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<IEmailSender>();
        var results = await sender.SendBatchAsync(
            [new EmailMessage("a@example.org", "Subject", "Text", "<p>Html</p>"), new EmailMessage("b@example.org", "Subject", "Text", null)], Ct);

        Assert.Equal(2, results.Count);
        Assert.All(results, result =>
        {
            Assert.Equal(EmailSendStatus.NotConfigured, result.Status);
            Assert.False(string.IsNullOrWhiteSpace(result.Message));
        });
    }
}
