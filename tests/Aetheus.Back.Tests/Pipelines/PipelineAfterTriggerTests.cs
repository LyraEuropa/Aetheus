// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Pipelines;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>Recette R-40: the <c>trigger: after</c> keys as the YAML is read and validated, the reference checked inside the
/// organization only, the text editor of the planner, and the drawing of a chained pipeline after its upstream.</summary>
public sealed class PipelineAfterTriggerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Stages = "stages:\n  - name: build\n    steps:\n      - name: hello\n        shell: echo hi\n";

    private static PipelineYamlDefinition Parse(string yaml) =>
        YamlParsingHelper.ParseAndValidate(yaml, out var error) ?? throw new InvalidOperationException(error);

    private static (List<string> Errors, List<string> Warnings) Validate(string yaml)
    {
        var (errors, warnings) = (new List<string>(), new List<string>());
        PipelineDefinitionValidator.ValidateDefinitionBasics(Parse(yaml), errors, warnings);
        return (errors, warnings);
    }

    [Fact]
    public void TheAfterBlock_IsRead_WithItsThreeKeys()
    {
        var definition = Parse("name: astranya-nightly\ntrigger: after\nafter:\n  project: Atlas\n  pipeline: atlas-nightly\n  when: success\n" + Stages);

        Assert.Equal("after", definition.Trigger);
        Assert.Equal(("Atlas", "atlas-nightly", "success"), (definition.After!.Project, definition.After.Pipeline, definition.After.When));
        Assert.Equal(PipelineTriggerType.Downstream, PipelineTriggerTypes.Parse(definition.Trigger));
    }

    [Fact]
    public void AValidAfterTrigger_HasNoError()
    {
        var (errors, warnings) = Validate("name: b\ntrigger: after\nafter:\n  project: Atlas\n  pipeline: a\n" + Stages);

        Assert.Empty(errors);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("name: b\ntrigger: after\nschedule: \"0 0 2 * * *\"\nafter:\n  pipeline: a\n", PipelineAfterTriggerValidator.ScheduleAndAfterError)]
    [InlineData("name: b\ntrigger: schedule\nschedule: \"0 0 2 * * *\"\nafter:\n  pipeline: a\n", PipelineAfterTriggerValidator.ScheduleAndAfterError)]
    [InlineData("name: b\ntrigger: after\nafter:\n  pipeline: b\n", PipelineAfterTriggerValidator.SelfReferenceError)]
    [InlineData("name: b\ntrigger: after\n", "needs an after: block")]
    [InlineData("name: b\ntrigger: after\nafter:\n  pipeline: a\n  when: failure\n", "after.when must be")]
    public void AnInvalidAfterTrigger_IsRefused(string head, string expected)
    {
        var (errors, _) = Validate(head + Stages);

        Assert.Contains(errors, error => error.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void AnAfterBlockUnderAnotherTrigger_IsAWarning()
    {
        var (errors, warnings) = Validate("name: b\ntrigger: manual\nafter:\n  pipeline: a\n" + Stages);

        Assert.Empty(errors);
        Assert.Contains(warnings, warning => warning.Contains("after:", StringComparison.Ordinal));
    }

    [Fact]
    public void SupersedeRunning_IsAcceptedWithoutWarning_ForTheAfterTrigger()
    {
        var (errors, warnings) = Validate("name: b\ntrigger: after\nsupersede_running: true\nafter:\n  pipeline: a\n" + Stages);

        Assert.Empty(errors);
        Assert.DoesNotContain(warnings, warning => warning.Contains("supersede_running", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(PipelineStatus.Success, null, true)]
    [InlineData(PipelineStatus.Failed, null, true)]
    [InlineData(PipelineStatus.Cancelled, "completed", true)]
    [InlineData(PipelineStatus.Success, "success", true)]
    [InlineData(PipelineStatus.Failed, "success", false)]
    [InlineData(PipelineStatus.Partial, "success", false)]
    [InlineData(PipelineStatus.Running, null, false)]
    public void FiresOn_CompletedIsAnyEnd_SuccessIsOnlyASuccess(PipelineStatus status, string? when, bool fires) =>
        Assert.Equal(fires, PipelineAfterTriggers.FiresOn(new PipelineAfterTrigger { Pipeline = "a", When = when }, status));

    [Fact]
    public async Task TheReference_ToAForeignOrMissingPipeline_GetsTheSameRefusal()
    {
        var repository = Substitute.For<IPipelineAfterTriggerRepository>();
        repository.GetProjectNameAsync(5, Arg.Any<CancellationToken>()).Returns("Astranya");
        // Organization 1 holds Atlas/nightly; the lookup is always bounded by the saving pipeline's organization.
        repository.FindInOrganizationAsync(1, "Atlas", "nightly", Arg.Any<CancellationToken>())
            .Returns(new PipelineAfterIdentity(9, "nightly", 3, "Atlas", 1));
        var validator = new PipelineAfterReferenceValidator(repository);
        var definition = Parse("name: b\ntrigger: after\nafter:\n  project: Atlas\n  pipeline: nightly\n" + Stages);
        var missing = Parse("name: b\ntrigger: after\nafter:\n  project: Atlas\n  pipeline: nope\n" + Stages);

        Assert.Null(await validator.ValidateAsync(definition, 1, 5, Ct));
        var foreign = await validator.ValidateAsync(definition, 2, 5, Ct);
        var absent = await validator.ValidateAsync(missing, 2, 5, Ct);

        Assert.NotNull(foreign);
        Assert.Equal(foreign!.Replace("nightly", "X", StringComparison.Ordinal), absent!.Replace("nope", "X", StringComparison.Ordinal));
        await repository.DidNotReceive().FindInOrganizationAsync(Arg.Is<int>(org => org != 1 && org != 2), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheReference_ToItselfInItsOwnProject_IsRefused()
    {
        var repository = Substitute.For<IPipelineAfterTriggerRepository>();
        repository.GetProjectNameAsync(3, Arg.Any<CancellationToken>()).Returns("Atlas");
        repository.FindInOrganizationAsync(1, "Atlas", "b", Arg.Any<CancellationToken>())
            .Returns(new PipelineAfterIdentity(9, "b", 3, "Atlas", 1));

        var error = await new PipelineAfterReferenceValidator(repository)
            .ValidateAsync(Parse("name: b\ntrigger: after\nafter:\n  project: Atlas\n  pipeline: b\n" + Stages), 1, 3, Ct);

        Assert.Equal(PipelineAfterTriggerValidator.SelfReferenceError, error);
    }

    [Fact]
    public async Task WithoutARepository_TheReferenceIsRefused()
    {
        var error = await new PipelineAfterReferenceValidator(null)
            .ValidateAsync(Parse("name: b\ntrigger: after\nafter:\n  pipeline: a\n" + Stages), 1, 3, Ct);

        Assert.NotNull(error);
    }

    [Fact]
    public void TheEditor_ReplacesTheScheduleByTheAfterBlock_AndBack()
    {
        const string Yaml = "name: b # nightly\ntrigger: schedule\nschedule: \"0 0 2 * * *\"\n" + Stages;

        var chained = PipelineAfterYamlEditor.SetAfter(Yaml, "Atlas", "atlas-nightly", "success");
        Assert.True(chained.Succeeded, chained.Error);
        var read = Parse(chained.Yaml!);
        Assert.Equal(("after", null), (read.Trigger, read.Schedule));
        Assert.Equal(("Atlas", "atlas-nightly", "success"), (read.After!.Project, read.After.Pipeline, read.After.When));
        Assert.Contains("# nightly", chained.Yaml, StringComparison.Ordinal);

        var back = PipelineScheduleChange.Prepare(chained.Yaml!, new ScheduleFrequencySpec(ScheduleFrequency.Weekly, 1, 2, 0), enabled: true);
        Assert.True(back.Succeeded, back.Error);
        var scheduled = Parse(back.Yaml!);
        Assert.Equal(("schedule", "0 0 2 * * 1"), (scheduled.Trigger, scheduled.Schedule));
        Assert.Null(scheduled.After);
    }

    [Theory]
    [InlineData("At\"las")]
    [InlineData("Atlas\n")]
    [InlineData("")]
    public void TheEditor_RefusesANameItCannotWriteSafely(string project) =>
        Assert.False(PipelineAfterYamlEditor.SetAfter("name: b\ntrigger: manual\n" + Stages, project, "a", "completed").Succeeded);

    [Fact]
    public void ChainedTasks_StartWhereTheUpstreamRunsEnd_HopByHop()
    {
        var two = new DateTime(2026, 11, 23, 2, 0, 0, DateTimeKind.Utc);
        var atlas = new ScheduledTaskDto
        {
            PipelineId = 1,
            PipelineName = "atlas-nightly",
            Enabled = true,
            DurationMinutes = 40,
            NextRunUtc = two,
            Occurrences = [new() { StartUtc = two, EndUtc = two.AddMinutes(40) }, new() { StartUtc = two.AddDays(2), EndUtc = two.AddDays(2).AddMinutes(40) }]
        };
        var astranya = new ScheduledTaskDto { PipelineId = 2, PipelineName = "astranya-nightly", Enabled = true, DurationMinutes = 30, AfterPipelineName = "atlas-nightly", AfterProjectName = "Atlas" };
        var third = new ScheduledTaskDto { PipelineId = 3, PipelineName = "third", Enabled = true, DurationMinutes = 10, AfterPipelineName = "astranya-nightly", AfterProjectName = "Astranya" };
        var orphan = new ScheduledTaskDto { PipelineId = 4, PipelineName = "orphan", Enabled = true, AfterPipelineName = "hidden", AfterProjectName = "Other" };

        // The follower is listed before its upstream: the order of the plan does not matter.
        var result = PipelineSchedulePlanChains.Resolve([(third, "Third"), (astranya, "Astranya"), (atlas, "Atlas"), (orphan, "Orphan")]);

        var drawnAstranya = result[1];
        Assert.Equal(1, drawnAstranya.AfterPipelineId);
        Assert.Equal([two.AddMinutes(40), two.AddDays(2).AddMinutes(40)], drawnAstranya.Occurrences.Select(o => o.StartUtc));
        Assert.Equal(two.AddMinutes(70), drawnAstranya.Occurrences[0].EndUtc);
        Assert.Equal(two.AddMinutes(40), drawnAstranya.NextRunUtc);
        Assert.Equal(2, result[0].AfterPipelineId);
        Assert.Equal(two.AddMinutes(70), result[0].Occurrences[0].StartUtc);
        // A followed pipeline absent from the plan (not readable, or not drawn) leaves the follower without occurrences.
        Assert.Null(result[3].AfterPipelineId);
        Assert.Empty(result[3].Occurrences);
    }

    [Fact]
    public void ACycleOfChainedTasks_IsLeftWithoutOccurrences()
    {
        var a = new ScheduledTaskDto { PipelineId = 1, PipelineName = "a", Enabled = true, AfterPipelineName = "b", AfterProjectName = "P" };
        var b = new ScheduledTaskDto { PipelineId = 2, PipelineName = "b", Enabled = true, AfterPipelineName = "a", AfterProjectName = "P" };

        var result = PipelineSchedulePlanChains.Resolve([(a, "P"), (b, "P")]);

        Assert.All(result, task => Assert.Empty(task.Occurrences));
        Assert.All(result, task => Assert.Null(task.AfterPipelineId));
    }
}
