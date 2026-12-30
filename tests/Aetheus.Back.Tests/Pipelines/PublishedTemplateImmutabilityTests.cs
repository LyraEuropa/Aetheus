// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Seeding;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// A numbered delivery template version is immutable once published: the seeder refuses to start when a
/// shipped file differs from the version a database already holds. aetheus-qa run 4112 stopped there after
/// 66bf0e6fd edited host-bluegreen-deploy v1 and v2 in place. Each numbered file is pinned by the digest of
/// the text the seeder compares (line endings folded, trimmed), so an edit fails here instead of at the next
/// deployment: a change ships as a new version file, with its digest added below.
/// </summary>
public sealed class PublishedTemplateImmutabilityTests
{
    private static readonly IReadOnlyDictionary<string, string> PublishedDigests =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["application-candidate-v1.yaml"] = "E518DBB44946507C765C7206E1351B9CC03B2FD25E3C4BE60A7783C9288D5788",
            ["application-candidate-v2.yaml"] = "140793BCE04ABF756465316C11C73929AF72E0AFF3D4E04AA6B32153D8F9F421",
            ["application-candidate-v3.yaml"] = "A6E5ADA4848B5D9209EF6FE83E49B357A60DA3E96BD81B464240F7CE0D3680F9",
            ["application-candidate-v4.yaml"] = "3D2E1D44E7785EB2C8D21E5C5E09028C04F688F18B9339593C6803BA7034712A",
            ["application-candidate-v5.yaml"] = "7B8B65CD8B2309B2E30DF597468E1C3FC889ECD0DDD113B6A7D23B8582CD9B3B",
            ["application-candidate-v6.yaml"] = "9597EA5C492E906A089C39A2597F1BF7FD65473D91227396E14D6E79A82F784F",
            ["application-candidate-v7.yaml"] = "00A18239F6D3BD4508076EBBD61680334BC402558B1A854C0B509DBCF9D89B79",
            ["application-candidate-v8.yaml"] = "09511F5E87DC08BBEA60B9E170D5753616B0E19B3A60C14E559759D0C126446B",
            ["application-candidate-v9.yaml"] = "61A0F8CA00C171AA041B95A96376791376922DA8667ADB1382D0E1C45C059155",
            ["application-candidate-v10.yaml"] = "21FF9ED1F53EFD54C050E8A3E3ABB2AA7149E92F154A749B85709B9147670B3F",
            ["application-light-v1.yaml"] = "05CF7FA9DE68651E16B44788DA4C58636811F8AE3C01792BACB3AABE3F316E19",
            ["application-promotion-v1.yaml"] = "02FFED7982ADE22B01B722F7FD312B348C66871D7FD03D8B2C9E58A9EA05B78C",
            ["host-bluegreen-deploy-v1.yaml"] = "04722E3C4E8C9CC766C597B43CE71207B2BA92E1C3CCF04E1127050D0E884723",
            ["host-bluegreen-deploy-v2.yaml"] = "283D3D5A3AC87A7CEF975F98F0AD711BC4D3AC2DCD5372B0FB24A7678B1DFACA",
            ["host-bluegreen-deploy-v3.yaml"] = "5DD21AF0CB16ADF53094202FA40944D85FEA12020F321994AAD59AB433E896FA",
            ["host-bluegreen-revert-v1.yaml"] = "14AB9D45A533F4B7E6C66A30F45541BB64FB4246611A2A41A741705E2AB915AA",
        };

    [Fact]
    public void EveryNumberedVersion_IsPinned()
    {
        var numbered = DeliveryTemplateCatalog.Definitions.Values
            .Where(definition => !DeliveryTemplateCatalog.IsGeneric(definition.Resources))
            .SelectMany(definition => definition.Resources)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(PublishedDigests.Keys.Order(StringComparer.Ordinal).ToArray(), numbered);
    }

    [Fact]
    public void NoPublishedVersion_IsEditedInPlace()
    {
        var edited = PublishedDigests
            .Where(entry => !string.Equals(
                Digest(DeliveryTemplateCatalog.ReadResource(entry.Key)), entry.Value, StringComparison.Ordinal))
            .Select(entry => entry.Key)
            .ToArray();

        Assert.Empty(edited);
    }

    /// <summary>The column holds 500 characters (PipelineTemplateConfigurations): a longer entry stops the application as it
    /// seeds its templates at startup.</summary>
    [Fact]
    public void WhatAVersionChanges_FitsItsColumn()
    {
        var tooLong = DeliveryTemplateCatalog.Definitions
            .SelectMany(entry => Enumerable.Range(1, entry.Value.Resources.Count()).Select(version => (Name: entry.Key, Version: version)))
            .Where(entry => DeliveryPipelineTemplateSeeder.GetChangelogEntry(entry.Name, entry.Version).Length > 500)
            .ToArray();

        Assert.Empty(tooLong);
    }

    private static string Digest(string yaml) =>
        Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Trim())));
}
