// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// Recette R-40: the <c>after:</c> block of a pipeline whose <c>trigger: after</c> starts it once another pipeline of the
/// same organization has finished, possibly in another project:
/// <code>
/// trigger: after
/// after:
///   project: Atlas            # the project of the pipeline to follow; absent = this pipeline's own project
///   pipeline: atlas-nightly   # the pipeline to follow
///   when: completed           # completed (default: whatever the outcome) or success
///   not_after: "06:30"        # optional (D21-29): latest start, HH:mm in time_zone; later, skipped for that night
///   not_before: "20:00"       # optional: start of the night window; default 12 hours before not_after
///   time_zone: Europe/Paris   # optional: IANA zone of both times; default UTC
/// </code>
/// The reference is resolved inside the organization of the pipeline that declares it, never elsewhere. No computed
/// property here: the definition is serialized back to YAML after template resolution, and one would come back as an
/// unknown key.
/// </summary>
public sealed record PipelineAfterTrigger
{
    /// <summary>The name of the project of the pipeline to follow; null or blank means this pipeline's own project.</summary>
    public string? Project { get; init; }

    /// <summary>The name of the pipeline to follow.</summary>
    public string Pipeline { get; init; } = string.Empty;

    /// <summary><see cref="PipelineAfterTriggers.WhenCompleted"/> (the default when absent) or
    /// <see cref="PipelineAfterTriggers.WhenSuccess"/>.</summary>
    public string? When { get; init; }

    /// <summary>D21-29: the latest local time (<c>HH:mm</c> in <see cref="TimeZone"/>) the pipeline may start at; when the
    /// followed run ends outside the night window that closes then, the start is skipped for that night, with its reason.
    /// Null: no bound (any end starts it).</summary>
    public string? NotAfter { get; init; }

    /// <summary>D21-29: the local time the night window opens at; null means 12 hours before <see cref="NotAfter"/>.</summary>
    public string? NotBefore { get; init; }

    /// <summary>D21-29: the IANA time zone of <see cref="NotAfter"/> and <see cref="NotBefore"/>; null means UTC.</summary>
    public string? TimeZone { get; init; }
}

/// <summary>The vocabulary and the rules of <see cref="PipelineAfterTrigger"/>, shared by the engine, the validation
/// and the planner.</summary>
public static class PipelineAfterTriggers
{
    /// <summary>The <c>trigger:</c> value of a pipeline started after another one.</summary>
    public const string TriggerValue = "after";

    /// <summary>Starts once the followed run is over, whatever its outcome: a failed upstream nightly does not block the
    /// next one.</summary>
    public const string WhenCompleted = "completed";

    /// <summary>Starts only when the followed run succeeded.</summary>
    public const string WhenSuccess = "success";

    /// <summary>The longest project or pipeline name the block accepts.</summary>
    public const int MaxNameLength = 200;

    /// <summary>True when <paramref name="trigger"/> is <see cref="TriggerValue"/>.</summary>
    public static bool IsAfterTrigger(string? trigger) =>
        string.Equals(trigger?.Trim(), TriggerValue, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the <c>when:</c> value is one the engine knows (absent included).</summary>
    public static bool IsKnownWhen(string? when) =>
        string.IsNullOrWhiteSpace(when)
        || string.Equals(when.Trim(), WhenCompleted, StringComparison.OrdinalIgnoreCase)
        || string.Equals(when.Trim(), WhenSuccess, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the block asks for a successful upstream run only.</summary>
    public static bool SuccessOnly(PipelineAfterTrigger after)
    {
        ArgumentNullException.ThrowIfNull(after);
        return string.Equals(after.When?.Trim(), WhenSuccess, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a followed run that ended in <paramref name="status"/> starts the pipeline: any terminal status for
    /// <see cref="WhenCompleted"/>, success only for <see cref="WhenSuccess"/>.</summary>
    public static bool FiresOn(PipelineAfterTrigger after, PipelineStatus status) =>
        status.IsTerminal() && (!SuccessOnly(after) || status == PipelineStatus.Success);

    /// <summary>D21-29: the length of the night window when only <c>not_after</c> is given.</summary>
    public static readonly TimeSpan DefaultWindowLength = TimeSpan.FromHours(12);

    /// <summary>D21-29: true when the block bounds the start (<c>not_after</c>).</summary>
    public static bool HasStartWindow(PipelineAfterTrigger after)
    {
        ArgumentNullException.ThrowIfNull(after);
        return !string.IsNullOrWhiteSpace(after.NotAfter);
    }

    /// <summary>D21-29: what is wrong with the start window of the block, or null when it is valid (or absent).</summary>
    public static string? StartWindowError(PipelineAfterTrigger after)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (!HasStartWindow(after))
            return string.IsNullOrWhiteSpace(after.NotBefore) && string.IsNullOrWhiteSpace(after.TimeZone)
                ? null
                : "after.not_before and after.time_zone only apply with after.not_after (the latest start).";
        if (!TryParseTime(after.NotAfter, out var notAfter))
            return "after.not_after must be a time HH:mm (for example \"06:30\").";
        if (!string.IsNullOrWhiteSpace(after.NotBefore))
        {
            if (!TryParseTime(after.NotBefore, out var notBefore))
                return "after.not_before must be a time HH:mm (for example \"20:00\").";
            if (notBefore == notAfter)
                return "after.not_before and after.not_after must differ: the window would be empty.";
        }

        return FindZone(after.TimeZone) is null ? $"after.time_zone '{after.TimeZone}' is not a known IANA time zone." : null;
    }

    /// <summary>D21-29: null when a start at <paramref name="startUtc"/> is inside the block's night window (or the block has
    /// none); otherwise why it is skipped for that night. Only for a block whose <see cref="StartWindowError"/> is null.</summary>
    public static string? OutsideStartWindow(PipelineAfterTrigger after, DateTime startUtc)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (!HasStartWindow(after) || !TryParseTime(after.NotAfter, out var notAfter) || FindZone(after.TimeZone) is not { } zone)
            return null;
        var notBefore = TryParseTime(after.NotBefore, out var opens) ? opens : notAfter.Add(-DefaultWindowLength);
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc), zone));
        var inside = notBefore < notAfter
            ? local >= notBefore && local < notAfter
            : local >= notBefore || local < notAfter;
        return inside ? null : string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"skipped for this night: it would start at {local:HH\\:mm} {zone.Id}, outside its night window {notBefore:HH\\:mm}-{notAfter:HH\\:mm} (after.not_after).");
    }

    /// <summary>The zone of a block (UTC when it names none), null when the name is unknown.</summary>
    public static TimeZoneInfo? FindZone(string? timeZone) =>
        string.IsNullOrWhiteSpace(timeZone) ? TimeZoneInfo.Utc
        : TimeZoneInfo.TryFindSystemTimeZoneById(timeZone.Trim(), out var zone) ? zone : null;

    private static bool TryParseTime(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value?.Trim(), ["HH:mm", "H:mm"], System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out time);

    /// <summary>The project named by the block, or <paramref name="ownProjectName"/> when it names none.</summary>
    public static string? ProjectOf(PipelineAfterTrigger after, string? ownProjectName)
    {
        ArgumentNullException.ThrowIfNull(after);
        return string.IsNullOrWhiteSpace(after.Project) ? ownProjectName : after.Project.Trim();
    }

    /// <summary>True when the block of a pipeline of project <paramref name="ownProjectName"/> follows pipeline
    /// <paramref name="upstreamPipelineName"/> of project <paramref name="upstreamProjectName"/>. Both names are compared
    /// exactly, as the validation finds them in the database.</summary>
    public static bool References(
        PipelineAfterTrigger after, string? ownProjectName, string upstreamProjectName, string upstreamPipelineName)
    {
        ArgumentNullException.ThrowIfNull(after);
        return string.Equals(after.Pipeline?.Trim(), upstreamPipelineName, StringComparison.Ordinal)
            && string.Equals(ProjectOf(after, ownProjectName), upstreamProjectName, StringComparison.Ordinal);
    }
}
