// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Tasks;
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Which Vault secrets a typed step (anything but a shell step) receives. A Vault is bound to the whole run,
/// so without this every typed step of a run that declares one would get every secret of it, and so would the
/// processes a function or a test run starts. A secret is told from an ordinary variable by the run's secret key
/// set (the Vault keys and their aliases), the same set <see cref="PipelineRunHelpers.ScopeStepEnvironment"/>
/// scopes shell steps with.
/// </summary>
/// <remarks>
/// A typed step keeps a Vault secret only when it declares it, never by default. It declares one by:
/// <list type="bullet">
/// <item><description>its <c>secrets:</c> list, on any typed step (the only channel of <c>dotnet-test</c>,
/// <c>substitute</c> and the other types that have no function);</description></item>
/// <item><description><c>type: aetheus</c>: the secrets its function lists in
/// <see cref="PipelineFunctionDescriptor.Secrets"/>, and any secret a <c>with:</c> value references as
/// <c>$(NAME)</c> or is exactly equal to (the way <c>key_variable</c> points a function at a differently named
/// variable);</description></item>
/// <item><description><c>smoke</c>: the credentials of its browser suite, which it reads by name.</description></item>
/// </list>
/// Not scoped here: <c>trigger</c> and <c>advance-branch</c> (they run on the control plane and hand no environment
/// to an agent), and <c>publish-observability</c>, whose own factory scopes it and also writes the per-run registry
/// credential under a name a Vault may hold. A variable that is not a Vault secret (a library value, a
/// <c>variables:</c> entry, a step output, a system variable) is never touched. A name stripped from a typed step
/// is written, without its value, to the step's log.
/// </remarks>
internal static class PipelineTypedStepSecrets
{
    /// <summary>The credentials of the <c>publish-observability</c> step, named so its factory keeps them
    /// (the registry credential itself is minted per run by the control plane, never read from a Vault).</summary>
    internal static readonly string[] ObservabilityPublication =
    [
        "AETHEUS_NUGET_SIGNING_PFX_BASE64", "AETHEUS_NUGET_SIGNING_PFX_PASSWORD",
        "AETHEUS_NUGET_SIGNING_CERTIFICATE_FINGERPRINT", "AETHEUS_PACKAGE_BASE_URL"
    ];

    private static readonly string[] SmokeCredentials = ["AETHEUS_SMOKE_ADMIN_USER", "AETHEUS_SMOKE_ADMIN_PASSWORD"];

    private static readonly HashSet<string> UnscopedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "trigger", "advance-branch", "publish-observability"
    };

    /// <summary>The environment of a task, and the names of the Vault secrets removed from it.</summary>
    internal sealed record Scoped(Dictionary<string, string> Environment, IReadOnlyList<string> Removed);

    /// <summary>The stored task environment, and the names removed from it (empty when nothing was).</summary>
    internal sealed record ScopedStored(string Stored, IReadOnlyList<string> Removed);

    /// <summary>Whether the step is a typed step whose task environment is scoped to its declared secrets.</summary>
    internal static bool Applies(PipelineStepDefinition step) =>
        !string.IsNullOrWhiteSpace(step.Type)
        && PipelineKnownStepTypes.IsKnown(step.Type)
        && !UnscopedTypes.Contains(step.Type);

    /// <summary>The names of the secrets this step declares, whether or not the run holds them.</summary>
    internal static IReadOnlyCollection<string> Declared(PipelineStepDefinition step)
    {
        var declared = new HashSet<string>(step.Secrets, StringComparer.OrdinalIgnoreCase);
        switch (step.Type?.ToLowerInvariant())
        {
            case PipelineFunctionCatalog.StepType:
                declared.UnionWith(PipelineFunctionCatalog.Find(step.Function)?.Secrets ?? []);
                declared.UnionWith(NamedByWith(step));
                break;
            case "smoke":
                declared.UnionWith(SmokeCredentials);
                break;
        }
        return declared;
    }

    /// <summary>A <c>with:</c> value names a secret by referencing it (<c>$(NAME)</c>) or by being exactly its name
    /// (<c>key_variable: NAME</c>); a name that merely occurs inside other text does not.</summary>
    private static IEnumerable<string> NamedByWith(PipelineStepDefinition step) =>
        step.With.Values.SelectMany(value =>
            PipelineCommandBuilder.ReferencedVariableNames(value).Append(value.Trim()));

    /// <summary>The environment without the run's secrets the step does not declare.</summary>
    internal static Scoped Scope(
        IReadOnlyDictionary<string, string> environment, IReadOnlySet<string> secretKeys, PipelineStepDefinition step) =>
        ScopeTo(environment, secretKeys, Declared(step));

    /// <summary>The environment without the run's secrets that are not in <paramref name="declared"/>.</summary>
    internal static Scoped ScopeTo(
        IReadOnlyDictionary<string, string> environment, IReadOnlySet<string> secretKeys,
        IReadOnlyCollection<string> declared)
    {
        var scoped = new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase);
        var removed = new List<string>();
        foreach (var key in secretKeys.Order(StringComparer.Ordinal))
        {
            if (!declared.Contains(key, StringComparer.OrdinalIgnoreCase) && scoped.Remove(key))
                removed.Add(key);
        }
        return new Scoped(scoped, removed);
    }

    /// <summary>The environment without any Vault secret. For the system tasks (clone, cleanup), which read the
    /// clone credentials the control plane mints and ordinary variables only.</summary>
    internal static Dictionary<string, string> WithoutSecrets(
        IReadOnlyDictionary<string, string> environment, IReadOnlySet<string> secretKeys) =>
        ScopeTo(environment, secretKeys, []).Environment;

    /// <summary>The stored (protected) task environment, scoped to what the step declares; the stored value
    /// itself when nothing had to be removed.</summary>
    internal static ScopedStored ScopeStored(
        IEncryptionService encryption, string storedEnvironment, IReadOnlySet<string> secretKeys,
        PipelineStepDefinition step)
    {
        var json = TaskEnvProtection.Unprotect(encryption, storedEnvironment);
        var environment = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        if (environment is null)
            return new ScopedStored(storedEnvironment, []);
        var scoped = Scope(environment, secretKeys, step);
        return scoped.Removed.Count == 0
            ? new ScopedStored(storedEnvironment, [])
            : new ScopedStored(
                TaskEnvProtection.Protect(encryption, JsonSerializer.Serialize(scoped.Environment)), scoped.Removed);
    }
}
