// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>
/// The JSON of a quality gate rule is a contract: the API answers AnalysisPolicyDto, the export file (SchemaVersion 1)
/// carries UpsertAnalysisPolicyRequest, and a policy revision stores its snapshot. The strings below were taken from the
/// code before the rule properties were shared through IAnalysisPolicyRules (lot gr21); they must stay byte-identical.
/// </summary>
public sealed class AnalysisPolicyJsonContractTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly DateTime Created = new(2026, 12, 1, 8, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Updated = new(2026, 12, 2, 9, 45, 0, DateTimeKind.Utc);

    [Fact]
    public void ThePolicyDto_KeepsItsJson()
    {
        var dto = new AnalysisPolicyDto
        {
            Id = 7,
            OrganizationId = 3,
            ProjectId = 11,
            PolicyKey = "security.high",
            Name = "No high finding",
            Category = AnalysisCategory.Container,
            ScannerKey = "trivy-image",
            RuleId = "CVE-*",
            SeverityThreshold = AnalysisSeverity.High,
            NewFindingsOnly = true,
            MetricKey = "coverage.line.percent",
            Operator = AnalysisPolicyOperator.LessThan,
            Threshold = 75.5,
            BranchPattern = "develop",
            EnvironmentPattern = "prod*",
            Behavior = AnalysisGateBehavior.Block,
            Priority = 40,
            Enabled = true,
            Version = 4,
            Scope = AnalysisPolicyScope.Project,
            IsInherited = true,
            IsOverride = true,
            IsEffective = false,
            OverriddenScope = AnalysisPolicyScope.Organization,
            CreatedAt = Created,
            UpdatedAt = Updated
        };

        Assert.Equal(
            """{"id":7,"organizationId":3,"projectId":11,"policyKey":"security.high","name":"No high finding","category":3,"scannerKey":"trivy-image","ruleId":"CVE-*","severityThreshold":4,"newFindingsOnly":true,"metricKey":"coverage.line.percent","operator":2,"threshold":75.5,"branchPattern":"develop","environmentPattern":"prod*","behavior":1,"priority":40,"enabled":true,"version":4,"scope":3,"isInherited":true,"isOverride":true,"isEffective":false,"overriddenScope":2,"createdAt":"2026-12-01T08:30:00Z","updatedAt":"2026-12-02T09:45:00Z"}""",
            JsonSerializer.Serialize(dto, Web));
    }

    [Fact]
    public void TheExportedRule_KeepsItsJson()
    {
        Assert.Equal(
            """{"policyKey":"security.high","name":"No high finding","category":3,"scannerKey":"trivy-image","ruleId":"CVE-*","severityThreshold":4,"newFindingsOnly":true,"metricKey":"coverage.line.percent","operator":2,"threshold":75.5,"branchPattern":"develop","environmentPattern":"prod*","behavior":1,"priority":40,"enabled":true}""",
            JsonSerializer.Serialize(Request(), Web));
    }

    [Fact]
    public void ThePolicySnapshot_KeepsItsJson_AndGivesBackTheSameRequest()
    {
        var policy = new AnalysisPolicy
        {
            Id = 7,
            Version = 4,
            OrganizationId = 3,
            ProjectId = 11,
            PolicyKey = "security.high",
            Name = "No high finding",
            Category = AnalysisCategory.Container,
            ScannerKey = "trivy-image",
            RuleId = "CVE-*",
            SeverityThreshold = AnalysisSeverity.High,
            NewFindingsOnly = true,
            MetricKey = "coverage.line.percent",
            Operator = AnalysisPolicyOperator.LessThan,
            Threshold = 75.5,
            BranchPattern = "develop",
            EnvironmentPattern = "prod*",
            Behavior = AnalysisGateBehavior.Block,
            Priority = 40,
            Enabled = true
        };

        var snapshot = AnalysisPolicySnapshot.Serialize(policy);

        Assert.Equal("""{"Id":7,"Version":4,"OrganizationId":3,"ProjectId":11,"PolicyKey":"security.high","Name":"No high finding","Category":3,"ScannerKey":"trivy-image","RuleId":"CVE-*","SeverityThreshold":4,"NewFindingsOnly":true,"MetricKey":"coverage.line.percent","Operator":2,"Threshold":75.5,"BranchPattern":"develop","EnvironmentPattern":"prod*","Behavior":1,"Priority":40,"Enabled":true,"Scope":3,"IsInherited":false,"IsOverride":false,"OverriddenScope":null}""", snapshot);
        Assert.Equal(Request(), AnalysisPolicySnapshot.DeserializeRequest(snapshot));
    }

    private static UpsertAnalysisPolicyRequest Request() => new()
    {
        PolicyKey = "security.high",
        Name = "No high finding",
        Category = AnalysisCategory.Container,
        ScannerKey = "trivy-image",
        RuleId = "CVE-*",
        SeverityThreshold = AnalysisSeverity.High,
        NewFindingsOnly = true,
        MetricKey = "coverage.line.percent",
        Operator = AnalysisPolicyOperator.LessThan,
        Threshold = 75.5,
        BranchPattern = "develop",
        EnvironmentPattern = "prod*",
        Behavior = AnalysisGateBehavior.Block,
        Priority = 40,
        Enabled = true
    };
}
