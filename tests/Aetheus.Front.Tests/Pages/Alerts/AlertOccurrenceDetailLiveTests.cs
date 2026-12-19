// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Alerts;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;

namespace Aetheus.Front.Tests.Pages;

/// <summary>
/// O-20: the page of an alert that fired follows its rule while it is open. The back pushes AlertRuleChanged to the
/// alerts group on every rule creation, change and deletion: the rule of this alert reads the alert again (its state
/// tile moves from active to disabled), another rule reads nothing. The page leaves the group when it closes.
/// </summary>
public sealed class AlertOccurrenceDetailLiveTests : BunitContext
{
    private const string Url = "api/alerts/occurrences/42";
    private readonly BunitTestHelper.TestHandler _handler;

    public AlertOccurrenceDetailLiveTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        this.UseInMemoryHubs();
        _handler.SetJsonResponse(Url, Occurrence(ruleIsEnabled: true));
    }

    private InMemoryHubServer Alerts => this.Hub("alerts");

    private static AlertOccurrenceDto Occurrence(bool ruleIsEnabled) => new()
    {
        Id = 42,
        AlertRuleId = 5,
        RuleName = "High CPU",
        RuleIsEnabled = ruleIsEnabled,
        ServerId = 11,
        ServerName = "web-1",
        Metric = "Cpu",
        Operator = ComparisonOperator.GreaterThan,
        Threshold = 80,
        ObservedValue = 95,
        Severity = AlertSeverity.Critical,
        TriggeredAt = new DateTime(2026, 10, 22, 16, 7, 15, DateTimeKind.Utc)
    };

    private int Reads() => _handler.RequestsSnapshot().Count(r => r.Method == "GET" && r.Url.EndsWith(Url, StringComparison.Ordinal));

    private async Task<IRenderedComponent<AlertOccurrenceDetail>> OpenAsync()
    {
        var cut = Render<AlertOccurrenceDetail>(parameters => parameters.Add(page => page.AlertId, 42L));
        cut.WaitForAssertion(() => Assert.Contains("High CPU", cut.Markup));
        await Alerts.WhenInvokedAsync("JoinAlertGroup");
        return cut;
    }

    [Fact]
    public async Task TheRuleOfTheAlert_DisabledElsewhere_ShowsDisabled_WithoutAReload()
    {
        var cut = await OpenAsync();
        Assert.Contains("Active", cut.Markup);
        Assert.DoesNotContain("Disabled", cut.Markup);
        _handler.SetJsonResponse(Url, Occurrence(ruleIsEnabled: false));

        await Alerts.PushAsync("AlertRuleChanged", 5);

        cut.WaitForAssertion(() => Assert.Contains("Disabled", cut.Markup));
    }

    [Fact]
    public async Task AnotherRule_ReadsNothing()
    {
        await OpenAsync();
        var reads = Reads();

        await Alerts.PushAsync("AlertRuleChanged", 6);

        Assert.Equal(reads, Reads());
    }

    [Fact]
    public async Task ClosingThePage_LeavesTheAlertsGroup()
    {
        await OpenAsync();

        await DisposeComponentsAsync();

        await Alerts.WhenInvokedAsync("LeaveAlertGroup");
    }
}
