// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Notifications.MailTemplates;
using Aetheus.Shared.Components.Notifications;

namespace Aetheus.Back.Tests;

/// <summary>R-30: the two mails of an automatic dependency update go through the same notification template as every other event, in
/// English and in French, with the project in the subject, the outcome worded and a link to the project page.</summary>
public sealed class DependencyUpdateMailTests
{
    private const string Origin = "https://aetheus.example.org";

    private static NotificationEmail Email(string eventType, string outcome) => new("reader@example.org", eventType, eventType,
        $$"""{"ProjectId":3,"ProjectName":"Shop","PackageName":"Newtonsoft.Json","FromVersion":"13.0.1","TargetVersion":"13.0.3","Advisory":"GHSA-xxxx","Branch":"aetheus/deps/Newtonsoft.Json-13.0.3","Outcome":"{{outcome}}"}""");

    [Theory]
    [InlineData(NotificationEventTypes.DependencyUpdateReady, "PullRequestOpened", null, "Aetheus - Shop - Tested update", "Dependency update tested", "Pull request opened on the project repository for your review")]
    [InlineData(NotificationEventTypes.DependencyUpdateReady, "PullRequestOpened", "\"fr-FR\"", "Aetheus - Shop - Mise à jour testée", "Mise à jour de dépendance testée", "Pull request ouverte sur le dépôt du projet pour votre revue")]
    [InlineData(NotificationEventTypes.DependencyUpdateReady, "PullRequestToOpenOnOrigin", null, "Aetheus - Shop - Tested update", "Dependency update tested", "open the merge request on its origin")]
    [InlineData(NotificationEventTypes.DependencyUpdateReady, "MergedCandidateLaunched", null, "Aetheus - Shop - Tested update", "Dependency update tested", "Merged into the integration branch and the project's candidate launched")]
    [InlineData(NotificationEventTypes.DependencyUpdateReady, "MergedCandidateLaunched", "\"fr-FR\"", "Aetheus - Shop - Mise à jour testée", "Mise à jour de dépendance testée", "Fusionnée dans la branche d'intégration, candidate du projet lancée")]
    [InlineData(NotificationEventTypes.DependencyUpdateAttention, "RunFailed", null, "Aetheus - Shop - Update to look at", "Dependency update needs attention", "A run of the branch did not succeed")]
    [InlineData(NotificationEventTypes.DependencyUpdateAttention, "IntegrationConflict", "\"fr-FR\"", "Aetheus - Shop - Mise à jour à examiner", "Mise à jour de dépendance à examiner", "ne se fusionne pas dans la branche de la mise à jour sans conflit")]
    [InlineData(NotificationEventTypes.DependencyUpdateAttention, "CandidateNotStarted", null, "Aetheus - Shop - Update to look at", "Dependency update needs attention", "Merged, but the candidate did not start")]
    [InlineData(NotificationEventTypes.DependencyUpdateAttention, "MergeNotAuthorized", null, "Aetheus - Shop - Update to look at", "Dependency update needs attention", "nobody may merge and launch the candidate")]
    [InlineData(NotificationEventTypes.DependencyUpdateAttention, "MergeFailed", "\"fr-FR\"", "Aetheus - Shop - Mise à jour à examiner", "Mise à jour de dépendance à examiner", "La fusion dans la branche d'intégration a échoué")]
    [InlineData(NotificationEventTypes.DependencyUpdateAttention, "BranchGone", null, "Aetheus - Shop - Update to look at", "Dependency update needs attention", "The update's branch is gone")]
    [InlineData(NotificationEventTypes.DependencyUpdateClosed, "BranchDeleted", null, "Aetheus - Shop - Update", "Dependency update branch retired", "Branch deleted from the project repository")]
    [InlineData(NotificationEventTypes.DependencyUpdateClosed, "BranchKeptMirror", "\"fr-FR\"", "Aetheus - Shop - Mise à jour", "Branche de mise à jour de dépendance retirée", "supprimer la branche sur son origine demande votre accord")]
    public void TheMail_IsWordedInTheRecipientsLanguage_WithTheOutcomeAndTheProject(
        string eventType, string outcome, string? languageJson, string subject, string title, string outcomeText)
    {
        var message = NotificationMailKit.Build(Email(eventType, outcome), Origin, languageJson);

        Assert.Equal(subject, message.Subject);
        Assert.Contains(title, message.TextBody, StringComparison.Ordinal);
        Assert.Contains(outcomeText, message.TextBody, StringComparison.Ordinal);
        Assert.Contains("Newtonsoft.Json", message.TextBody, StringComparison.Ordinal);
        Assert.Contains("href=\"" + Origin + "/projects/3/overview\"", message.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain(outcome, message.TextBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "Aetheus - Shop - Fix by hand", "Vulnerable dependency to fix by hand", "The bump or the pin of the package was refused", "What to do")]
    [InlineData("\"fr-FR\"", "Aetheus - Shop - À corriger à la main", "Dépendance vulnérable à corriger à la main", "La montée ou l'épinglage du paquet a été refusé", "Que faire")]
    public void TheManualFixMail_NamesThePackageTheAdvisoryAndTheExactLineToAdd(
        string? languageJson, string subject, string title, string outcomeText, string instructionLabel)
    {
        // O-23: what Aetheus could not do itself is told with the line to add, in the recipient's language around it.
        const string line = "<PackageVersion Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />";
        var payload = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["ProjectId"] = 3,
            ["ProjectName"] = "Shop",
            ["PackageName"] = "Newtonsoft.Json",
            ["FromVersion"] = "13.0.1",
            ["TargetVersion"] = "13.0.3",
            ["Advisory"] = "GHSA-xxxx",
            ["Outcome"] = "BumpRefused",
            ["Detail"] = "NotPinnable: 2 projects.",
            ["Instruction"] = $"In Directory.Packages.props: {line}"
        });
        var email = new NotificationEmail("reader@example.org", NotificationEventTypes.DependencyUpdateManual, NotificationEventTypes.DependencyUpdateManual, payload);

        var message = NotificationMailKit.Build(email, Origin, languageJson);

        Assert.Equal(subject, message.Subject);
        Assert.Contains(title, message.TextBody, StringComparison.Ordinal);
        Assert.Contains(outcomeText, message.TextBody, StringComparison.Ordinal);
        Assert.Contains(instructionLabel, message.TextBody, StringComparison.Ordinal);
        Assert.Contains(line, message.TextBody, StringComparison.Ordinal);
        Assert.Contains("GHSA-xxxx", message.TextBody, StringComparison.Ordinal);
        Assert.Contains("13.0.1", message.TextBody, StringComparison.Ordinal);
        // The markup of the line is shown, never rendered: the HTML carries it encoded.
        Assert.DoesNotContain(line, message.HtmlBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "Packages", "No version fixes these vulnerable packages yet")]
    [InlineData("\"fr-FR\"", "Paquets", "Aucune version ne corrige encore ces paquets vulnérables")]
    public void TheNoFixMail_ListsEveryPackageOfTheProjectInOneMail(string? languageJson, string label, string outcomeText)
    {
        // O-23: the matches no version fixes yet are told together, one mail per project and pass.
        var payload = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["ProjectId"] = 3,
            ["ProjectName"] = "Shop",
            ["Packages"] = new[] { "Newtonsoft.Json 13.0.1 (GHSA-1)", "Serilog 2.0.0 (GHSA-2)" },
            ["Outcome"] = "NoFixedVersion",
            ["Instruction"] = "No version fixes these packages yet."
        });
        var email = new NotificationEmail("reader@example.org", NotificationEventTypes.DependencyUpdateManual, NotificationEventTypes.DependencyUpdateManual, payload);

        var message = NotificationMailKit.Build(email, Origin, languageJson);

        Assert.Contains(label, message.TextBody, StringComparison.Ordinal);
        Assert.Contains("Newtonsoft.Json 13.0.1 (GHSA-1), Serilog 2.0.0 (GHSA-2)", message.TextBody, StringComparison.Ordinal);
        Assert.Contains(outcomeText, message.TextBody, StringComparison.Ordinal);
    }

    [Fact]
    public void TheProjectIdentifier_IsNotShownAsARow()
    {
        var message = NotificationMailKit.Build(Email(NotificationEventTypes.DependencyUpdateReady, "PullRequestOpened"), Origin);

        Assert.DoesNotContain("Project ID", message.TextBody, StringComparison.Ordinal);
    }
}
