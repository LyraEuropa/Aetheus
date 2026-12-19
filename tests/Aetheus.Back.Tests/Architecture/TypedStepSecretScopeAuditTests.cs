// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// The Vault secrets a typed step receives are scoped by the dispatcher after the typed task factory returned
/// (<c>PipelineStepTaskDispatcher.ScopeTypedTaskSecrets</c>, R-23). That works because a factory builds the task and
/// hands it over in one synchronous stretch: the task is tracked and marked dispatched, nothing yields afterwards,
/// and no other code can save the task before the scope is applied. A factory that awaited between tracking the task
/// and returning (a save, a lookup) could persist its environment, Vault secrets included, before the scope. This
/// guard fails when such an <c>await</c> appears, so the scope stays structural without pre-scoping the shared
/// variables, which later steps of the leg read and mutate.
/// </summary>
public sealed class TypedStepSecretScopeAuditTests
{
    private static readonly string[] TaskHandOver = ["TrackTask(", "TrackTypedTask(", "MarkStepDispatched("];

    [Fact]
    public void ATypedTaskFactory_NeverAwaitsBetweenTrackingATaskAndReturningIt()
    {
        var directory = Path.Combine(RepositoryScan.Root, "src", "Aetheus.Back", "Components", "Pipelines");
        var files = RepositoryScan.Enumerate(directory, "*.cs")
            .Where(file => file.EndsWith("TaskFactory.cs", StringComparison.Ordinal)
                || file.EndsWith("PipelineStepTaskBuilder.cs", StringComparison.Ordinal)
                || file.EndsWith("PipelineStepTaskDispatcher.cs", StringComparison.Ordinal))
            .ToList();
        Assert.True(files.Count >= 8, $"Expected the typed task factories, the builder and the dispatcher, found {files.Count}.");

        var offenders = files.SelectMany(AwaitsAfterAHandOver).ToList();

        Assert.True(offenders.Count == 0,
            "A typed task is tracked and then awaited on before its method returns, so it could be saved with the Vault "
            + "secrets of the run before the dispatcher scopes them:" + Environment.NewLine
            + string.Join(Environment.NewLine, offenders));
    }

    [Fact]
    public void TheGuardSeesTheHandOversItProtects()
    {
        var directory = Path.Combine(RepositoryScan.Root, "src", "Aetheus.Back", "Components", "Pipelines");
        var handOvers = RepositoryScan.Enumerate(directory, "PipelineStepTaskBuilder.cs")
            .SelectMany(File.ReadAllLines)
            .Count(line => TaskHandOver.Any(marker => line.Contains(marker, StringComparison.Ordinal)));

        Assert.True(handOvers > 0, "The task builder no longer tracks a task: the guard scans nothing.");
    }

    private static IEnumerable<string> AwaitsAfterAHandOver(string file)
    {
        var lines = File.ReadAllLines(file);
        for (var index = 0; index < lines.Length; index++)
        {
            if (!TaskHandOver.Any(marker => lines[index].Contains(marker, StringComparison.Ordinal)))
                continue;
            // A method of these classes ends at the first closing brace indented by one class level.
            for (var next = index + 1; next < lines.Length && lines[next].TrimEnd() != "    }"; next++)
            {
                if (lines[next].Contains("await ", StringComparison.Ordinal))
                    yield return $"{Path.GetFileName(file)}:{next + 1} awaits after the task hand-over at line {index + 1}";
            }
        }
    }
}
