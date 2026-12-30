// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers;
using Aetheus.Front.Tests.TestDoubles;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>What Aetheus and the agents write in English about a scheduled reboot (what it waits for, how its order ended) is
/// said in the user's language, with the real resources of both languages.</summary>
public sealed class ServerRebootOutcomeTextTests
{
    private const string At = "21/12/2026 02:05 (Europe/Paris)";
    private const string Dpkg = "dpkg reste verrouillé (apt, dpkg ou unattended-upgrades installe des paquets)";

    private static ServerRebootScheduleDto Schedule(RebootScheduleOutcome outcome) => new()
    {
        Enabled = true,
        TimeZoneId = "Europe/Paris",
        LastOutcome = outcome,
        LastOutcomeAtUtc = new DateTime(2026, 12, 21, 1, 5, 0, DateTimeKind.Utc)
    };

    [Theory]
    [InlineData(ServerRebootOutcomeDetails.PackageCheck, "un contrôle des paquets fait après les mises à jour du système (elles ne se sont pas terminées proprement)")]
    [InlineData(ServerRebootOutcomeDetails.OrderLost, "un signe de l'agent : son dernier ordre de redémarrage s'est perdu")]
    [InlineData(ServerRebootOutcomeDetails.OrderRefused + "ServerBusy", "un nouvel essai : l'agent a refusé son dernier ordre de redémarrage (une tâche tournait sur le serveur)")]
    [InlineData(ServerTaskNames.SystemUpdateBeforeReboot, "les mises à jour du système avant le redémarrage")]
    [InlineData(ServerRebootOutcomeDetails.UpdateUnitRunning, "les mises à jour du système, encore en cours sur l'hôte")]
    [InlineData(ServerRebootOutcomeDetails.DpkgLockHeld, Dpkg)]
    [InlineData("production deployment app, run 12, run 1337", "le déploiement en production app, run 12 (run 1337)")]
    [InlineData(ServerRebootOutcomeDetails.PackageStateUnknown + "/proc/locks could not be read",
        "un état des paquets lisible par l'agent ; sa dernière lecture a échoué : /proc/locks could not be read")]
    // The name of a task is data: shown as it is.
    [InlineData("Build - nightly", "Build - nightly")]
    public void WhatThePostponedRebootWaitsFor_IsSaidInFrench(string detail, string expected) =>
        Assert.Equal($"Reporté depuis le {At}, en attente de : {expected}",
            ServerRebootStatusText.Outcome(ResxLocalizer.French(), Schedule(RebootScheduleOutcome.Postponed) with { OutcomeDetail = detail }));

    [Theory]
    [InlineData(ServerRebootOutcomeDetails.DpkgInterrupted, "une installation a été interrompue (/var/lib/dpkg/updates n'est pas vide)")]
    [InlineData(ServerRebootOutcomeDetails.DpkgAudit + "libc6", "dpkg --audit signale des paquets à moitié installés : libc6")]
    [InlineData(ServerRebootOutcomeDetails.RefusedInterrupted, "l'agent a refusé le redémarrage")]
    public void WhyDpkgIsHalfDone_IsSaidInFrench(string detail, string expected) =>
        Assert.Contains($"({expected})", ServerRebootStatusText.Outcome(ResxLocalizer.French(), Schedule(RebootScheduleOutcome.Skipped) with
        {
            SkipReason = RebootSkipReason.PackagesInterrupted,
            OutcomeDetail = detail
        }), StringComparison.Ordinal);

    // A host that goes down takes its agent with it: the order's task is closed as replaced, which is not a failed reboot.
    // Nor is one whose result could not be reported.
    [Theory]
    [InlineData(TaskFailureCodes.AgentSessionReplaced)]
    [InlineData(TaskFailureCodes.ToolError)]
    public void AnOrderWhoseAgentWentDown_IsNotSaidFailed(string code) =>
        Assert.Equal($"Result unknown since {At}: the agent did not report back (the server may have rebooted)",
            ServerRebootStatusText.Outcome(ResxLocalizer.English(), Schedule(RebootScheduleOutcome.Ordered) with
            {
                LastTaskStatus = TaskExecutionStatus.Failed,
                LastTaskFailureCode = code
            }));

    [Fact]
    public void ACommandThatLeft_IsNotSaidDone_BeforeTheHostSaysSo() =>
        Assert.Equal($"Reboot command sent on {At}: the host has not said yet that it rebooted",
            ServerRebootStatusText.Outcome(ResxLocalizer.English(), Schedule(RebootScheduleOutcome.Ordered) with { LastTaskStatus = TaskExecutionStatus.Success }));

    [Theory]
    [InlineData(TaskExecutionStatus.Success, null)]
    [InlineData(TaskExecutionStatus.Timeout, null)]
    [InlineData(TaskExecutionStatus.Failed, TaskFailureCodes.ToolError)]
    public void AnOrderTakenWithoutAReboot_IsSaid_HoweverItEnded(TaskExecutionStatus status, string? code) =>
        Assert.Equal($"Pas de redémarrage le {At} : l'agent a pris l'ordre, mais l'hôte n'a pas redémarré",
            ServerRebootStatusText.Outcome(ResxLocalizer.French(), Schedule(RebootScheduleOutcome.Skipped) with
            {
                SkipReason = RebootSkipReason.NotRebooted,
                OutcomeDetail = ServerRebootOutcomeDetails.HostNotRebooted,
                LastTaskStatus = status,
                LastTaskFailureCode = code
            }));

    [Fact]
    public void AHostThatRebooted_IsSaidDone_WhateverItsTaskSays() =>
        Assert.Equal($"Done on {At}", ServerRebootStatusText.Outcome(ResxLocalizer.English(), Schedule(RebootScheduleOutcome.Rebooted) with
        {
            LastTaskStatus = TaskExecutionStatus.Failed,
            LastTaskFailureCode = TaskFailureCodes.AgentSessionReplaced
        }));

    [Theory]
    [InlineData(TaskExecutionStatus.Failed, null, null, "the reboot command did not succeed")]
    [InlineData(TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused, "ServerBusy", "the agent refused the order: a task was running on the server")]
    [InlineData(TaskExecutionStatus.Failed, TaskFailureCodes.InfrastructureMismatch, "Reboot order withdrawn", "no agent took the order")]
    [InlineData(null, null, null, "no agent took the order")]
    public void AnOrderThatEndedWithoutAReboot_SaysHow(TaskExecutionStatus? status, string? code, string? reason, string expected) =>
        Assert.Equal($"No reboot on {At}: {expected}", ServerRebootStatusText.Outcome(ResxLocalizer.English(),
            Schedule(RebootScheduleOutcome.Skipped) with
            {
                SkipReason = RebootSkipReason.NotRebooted,
                LastTaskStatus = status,
                LastTaskFailureCode = code,
                LastTaskFailureReason = reason
            }));
}
