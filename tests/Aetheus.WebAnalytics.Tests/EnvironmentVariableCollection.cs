// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.WebAnalytics.Tests;

/// <summary>Test classes that set process environment variables, or that read <c>Enabled=false</c>
/// back through <c>AddAetheusWebAnalytics</c> (which <c>AETHEUS_WEB_ANALYTICS_ENABLED</c> overrides),
/// run one after the other instead of in parallel.</summary>
[CollectionDefinition(Name)]
public sealed class EnvironmentVariableCollection
{
    public const string Name = "Process environment variables";
}
