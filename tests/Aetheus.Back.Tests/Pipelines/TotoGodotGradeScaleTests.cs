// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Tests.Architecture;
using YamlDotNet.RepresentationModel;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// The Toto Godot analysis fixture grades with the scales of the generic application-quality and application-security
/// templates, rule for rule (docs/contracts/godot-pipeline-recipe.md). The grading blocks are read from both files and
/// compared as data, so a rule added, removed or retuned on either side fails here instead of drifting silently.
/// </summary>
public sealed class TotoGodotGradeScaleTests
{
    private static readonly string Fixture = Path.Combine("deploy", "pipelines", "toto-godot-analysis.yaml");

    [Theory]
    [InlineData("quality", "application-quality.yaml")]
    [InlineData("security", "application-security.yaml")]
    public void TheFixtureGrading_IsTheTemplateGrading(string scope, string template)
    {
        var expected = Grading(Path.Combine("deploy", "pipeline-templates", "generic", template), scope);
        var actual = Grading(Fixture, scope);

        Assert.Equal(Canonical(expected), Canonical(actual));
        Assert.NotEmpty(((YamlSequenceNode)actual["rules"]).Children);
    }

    /// <summary>The <c>analysis_grading</c> of the only analysis-gate step of <paramref name="scope"/>.</summary>
    private static YamlMappingNode Grading(string relativePath, string scope)
    {
        var yaml = new YamlStream();
        using (var reader = new StringReader(File.ReadAllText(Path.Combine(RepositoryScan.Root, relativePath))))
            yaml.Load(reader);
        var stages = (YamlSequenceNode)((YamlMappingNode)yaml.Documents[0].RootNode)["stages"];
        var gradings = stages.Children.Cast<YamlMappingNode>()
            .Where(stage => stage.Children.ContainsKey(new YamlScalarNode("steps")))
            .SelectMany(stage => ((YamlSequenceNode)stage["steps"]).Children.Cast<YamlMappingNode>())
            .Where(step => Scalar(step, "type") == "analysis-gate" && Scalar(step, "analysis_scope") == scope)
            .Select(step => (YamlMappingNode)step["analysis_grading"])
            .ToList();
        return Assert.Single(gradings);
    }

    private static string? Scalar(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? (value as YamlScalarNode)?.Value : null;

    /// <summary>One line per scalar with its path, keys sorted inside a mapping and sequence order kept: comments,
    /// key order and quoting are not part of a scale, every value is.</summary>
    private static List<string> Canonical(YamlNode node)
    {
        var lines = new List<string>();
        Walk(node, string.Empty, lines);
        return lines;
    }

    private static void Walk(YamlNode node, string path, List<string> lines)
    {
        switch (node)
        {
            case YamlScalarNode scalar:
                lines.Add($"{path} = {scalar.Value}");
                break;
            case YamlSequenceNode sequence:
                for (var index = 0; index < sequence.Children.Count; index++)
                    Walk(sequence.Children[index], $"{path}[{index}]", lines);
                break;
            case YamlMappingNode mapping:
                foreach (var entry in mapping.Children.OrderBy(item => ((YamlScalarNode)item.Key).Value, StringComparer.Ordinal))
                    Walk(entry.Value, $"{path}.{((YamlScalarNode)entry.Key).Value}", lines);
                break;
        }
    }
}
