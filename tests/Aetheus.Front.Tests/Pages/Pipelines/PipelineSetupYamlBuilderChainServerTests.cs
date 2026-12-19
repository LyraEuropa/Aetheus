// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using YamlDotNet.Serialization;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>2026-11-22 (OETest run 3627): the YAML the wizard writes is committed to the project's source repository, which may
/// be public, so it names no server, not even for the production deployment and the fast release of a setup that has a
/// production server. The candidate still chains to the deployment (R-36, run 3119): the follower takes its server at launch
/// from what Aetheus records (the library <c>&lt;slug&gt;.prod</c>, else the production environment), never from its YAML.</summary>
public sealed class PipelineSetupYamlBuilderChainServerTests
{
    private static readonly IDeserializer Yaml = new DeserializerBuilder().Build();

    private static PipelineSetupYamlInput Input() => new(
        "atlas", (true, true, false), "package-web-analytics-dotnet",
        Rollback: true, Quality: true, Security: true, Qa: true, QaExtended: false, SecurityHistory: false,
        ["candidate", "deploy-prod", "release-fast"], RunDeployAfterCandidate: true);

    [Theory]
    [InlineData("atlas-deploy-prod", "application-deploy-prod")]
    [InlineData("atlas-deploy-prod", "application-deploy-prod-front-back")]
    [InlineData("atlas-release-fast", "application-release-fast")]
    public void TheDeploymentAndTheFastReleaseYaml_NameNoServer_ForASetupWithAProductionServer(string pipeline, string template)
    {
        // What the production setup of a project whose production server is build-host-01.example hands the builder.
        var production = new PipelineSetupProductionInput("deploy/compose/remote.compose.yml", "bluegreen");

        var yaml = PipelineSetupYamlBuilder.Build(pipeline, template, 3, Input(), production);

        Assert.DoesNotContain("build-host-01.example", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("deployServer", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("allowed_values", yaml, StringComparison.Ordinal);
        var parsed = Yaml.Deserialize<Dictionary<object, object>>(yaml);
        Assert.False(parsed.ContainsKey("parameters"));
        // What the setup knows of the Compose file is still written: only the server moved out of the YAML.
        var variables = (Dictionary<object, object>)parsed["variables"];
        Assert.Equal("deploy/compose/remote.compose.yml", variables["COMPOSE_FILE"]);
        Assert.Equal("bluegreen", variables["DEPLOY_STRATEGY"]);
    }

    [Fact]
    public void TheCandidate_StillChainsToTheDeployProd_WhichCarriesNoServerOfItsOwn()
    {
        var production = new PipelineSetupProductionInput("deploy/compose.yml", "replace");

        var candidate = PipelineSetupYamlBuilder.Build("atlas-candidate", "application-candidate", 3, Input(), production);
        var deploy = PipelineSetupYamlBuilder.Build("atlas-deploy-prod", "application-deploy-prod", 3, Input(), production);

        Assert.Contains("pipeline: atlas-deploy-prod", candidate, StringComparison.Ordinal);
        Assert.DoesNotContain("deployServer", deploy, StringComparison.Ordinal);
    }
}
