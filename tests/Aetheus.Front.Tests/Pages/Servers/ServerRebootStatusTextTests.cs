// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers;
using Aetheus.Front.Resources;
using Microsoft.Extensions.Localization;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>Recette R-8: the sentence said for each outcome of a reboot schedule, and which of them carry the detail.</summary>
public sealed class ServerRebootStatusTextTests
{
    private const string At = "14/12/2026 08:30 UTC";
    private static readonly DateTime OutcomeAt = new(2026, 12, 14, 8, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(RebootSkipReason.ServerBusy, "ServerRebootSkippedBusy|" + At + "|detail")]
    [InlineData(RebootSkipReason.NotRequired, "ServerRebootSkippedNotRequired|" + At)]
    [InlineData(RebootSkipReason.NeedUnknown, "ServerRebootSkippedNeedUnknown|" + At)]
    [InlineData(RebootSkipReason.PackagesInterrupted, "ServerRebootSkippedPackagesInterrupted|" + At + "|detail")]
    [InlineData(RebootSkipReason.PackagesUnchecked, "ServerRebootSkippedPackagesUnchecked|" + At)]
    [InlineData(RebootSkipReason.PackageStateUnknown, "ServerRebootSkippedPackageStateUnknown|" + At + "|detail")]
    [InlineData(RebootSkipReason.PackageCheckMissing, "ServerRebootSkippedPackageCheckMissing|" + At)]
    [InlineData(RebootSkipReason.Missed, "ServerRebootSkippedMissed|" + At)]
    [InlineData(RebootSkipReason.None, "ServerRebootSkippedMissed|" + At)]
    public void Skipped_SaysItsReason(RebootSkipReason reason, string expected)
    {
        var schedule = new ServerRebootScheduleDto
        {
            LastOutcome = RebootScheduleOutcome.Skipped,
            LastOutcomeAtUtc = OutcomeAt,
            SkipReason = reason,
            OutcomeDetail = "detail"
        };

        Assert.Equal(expected, ServerRebootStatusText.Outcome(new KeyAndArgumentsLocalizer(), schedule));
    }

    [Fact]
    public void SkippedBusy_WithoutDetail_SaysAnEmptyDetail()
    {
        var schedule = new ServerRebootScheduleDto { LastOutcome = RebootScheduleOutcome.Skipped, LastOutcomeAtUtc = OutcomeAt, SkipReason = RebootSkipReason.ServerBusy };

        Assert.Equal("ServerRebootSkippedBusy|" + At + "|", ServerRebootStatusText.Outcome(new KeyAndArgumentsLocalizer(), schedule));
    }

    [Theory]
    [InlineData(ServerRebootOrder.PackageCheckMissingDetail, "ServerRebootPostponedPackageCheckMissing|" + At)]
    [InlineData("build", "ServerRebootPostponed|" + At + "|build")]
    public void Postponed_SaysWhatItWaitsFor(string detail, string expected)
    {
        var schedule = new ServerRebootScheduleDto { LastOutcome = RebootScheduleOutcome.Postponed, LastOutcomeAtUtc = OutcomeAt, OutcomeDetail = detail };

        Assert.Equal(expected, ServerRebootStatusText.Outcome(new KeyAndArgumentsLocalizer(), schedule));
    }

    // Returns "key|arg1|arg2" so a test sees which sentence was chosen and which values it was given.
    private sealed class KeyAndArgumentsLocalizer : IStringLocalizer<AppStrings>
    {
        private static readonly HashSet<string> WithDetail =
            ["ServerRebootSkippedBusy", "ServerRebootSkippedPackagesInterrupted", "ServerRebootSkippedPackageStateUnknown", "ServerRebootPostponed"];

        public LocalizedString this[string name] => new(name, WithDetail.Contains(name) ? name + "|{0}|{1}" : name + "|{0}");
        public LocalizedString this[string name, params object[] arguments] => this[name];
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
