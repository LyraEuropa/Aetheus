// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// D21-29 (user decision 2026-12-21, "puis"): a nightly chained after another one (<c>trigger: after</c>) starts when its
/// predecessor finishes, but only inside its night window (<c>after.not_after</c>, the latest start): past it, that night
/// is skipped with a visible reason, never started in the daytime. The YAML as read and validated, the engine over the real
/// clock rule (a fake clock), the planner's drawing and the planner's editor.
/// </summary>
public sealed class PipelineAfterNightWindowTests
{
    private const int UpstreamRunId = 99;
    private const int Organization = 1;
    private const int Ats = 20;

    private const string Stages = "stages:\n  - name: build\n    steps:\n      - name: hello\n        shell: echo hi\n";

    // ats-nightly after astranya-nightly, at the latest at 06:30 Paris (05:30 UTC in December).
    private const string AtsYaml = "name: ats-nightly\ntrigger: after\nafter:\n  project: Astranya\n  pipeline: astranya-nightly\n"
        + "  when: completed\n  not_after: \"06:30\"\n  time_zone: Europe/Paris\n" + Stages;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PipelineYamlDefinition Parse(string yaml) =>
        YamlParsingHelper.ParseAndValidate(yaml, out var error) ?? throw new InvalidOperationException(error);

    private static List<string> Errors(string yaml)
    {
        var (errors, warnings) = (new List<string>(), new List<string>());
        PipelineDefinitionValidator.ValidateDefinitionBasics(Parse(yaml), errors, warnings);
        return errors;
    }

    // ---------------------------------------------------------------- the YAML

    [Fact]
    public void TheNightWindow_IsRead_AndValid()
    {
        var after = Parse(AtsYaml).After!;

        Assert.Equal(("06:30", null, "Europe/Paris"), (after.NotAfter, after.NotBefore, after.TimeZone));
        Assert.Empty(Errors(AtsYaml));
    }

    [Theory]
    [InlineData("  not_after: \"6h30\"\n", "after.not_after must be a time HH:mm")]
    [InlineData("  not_after: \"06:30\"\n  not_before: \"25:00\"\n", "after.not_before must be a time HH:mm")]
    [InlineData("  not_after: \"06:30\"\n  not_before: \"06:30\"\n", "the window would be empty")]
    [InlineData("  not_after: \"06:30\"\n  time_zone: Mars/Olympus\n", "is not a known IANA time zone")]
    [InlineData("  time_zone: Europe/Paris\n", "only apply with after.not_after")]
    public void AnInvalidNightWindow_IsRefused(string window, string expected)
    {
        var yaml = "name: ats-nightly\ntrigger: after\nafter:\n  project: Astranya\n  pipeline: astranya-nightly\n" + window + Stages;

        Assert.Contains(Errors(yaml), error => error.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    // 06:29 Paris (05:29 UTC): inside.
    [InlineData(5, 29, true)]
    // 06:30 Paris: the bound itself is past.
    [InlineData(5, 30, false)]
    // 14:00 Paris: daytime, never.
    [InlineData(13, 0, false)]
    // 18:30 Paris: the default window opens 12 hours before 06:30.
    [InlineData(17, 30, true)]
    // 23:40 Paris: inside, across midnight.
    [InlineData(22, 40, true)]
    public void TheWindow_ClosesAtNotAfter_AndOpens12HoursBefore_ByDefault(int hourUtc, int minuteUtc, bool inside)
    {
        var after = Parse(AtsYaml).After!;

        var reason = PipelineAfterTriggers.OutsideStartWindow(after, new DateTime(2026, 12, 22, hourUtc, minuteUtc, 0, DateTimeKind.Utc));

        Assert.Equal(inside, reason is null);
        if (!inside)
            Assert.Contains("outside its night window 18:30-06:30", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AnExplicitOpening_IsHonoured_AndUtcIsTheDefaultZone()
    {
        var after = new PipelineAfterTrigger { Pipeline = "a", NotAfter = "06:00", NotBefore = "01:00" };

        Assert.NotNull(PipelineAfterTriggers.OutsideStartWindow(after, new DateTime(2026, 12, 22, 0, 30, 0, DateTimeKind.Utc)));
        Assert.Null(PipelineAfterTriggers.OutsideStartWindow(after, new DateTime(2026, 12, 22, 1, 0, 0, DateTimeKind.Utc)));
        Assert.NotNull(PipelineAfterTriggers.OutsideStartWindow(after, new DateTime(2026, 12, 22, 6, 0, 0, DateTimeKind.Utc)));
    }

    // ---------------------------------------------------------------- the engine

    private sealed class Engine
    {
        public IPipelineRunService RunService { get; } = Substitute.For<IPipelineRunService>();
        public IAuditService Audit { get; } = Substitute.For<IAuditService>();
        public FakeTimeProvider Clock { get; } = new();
        public PipelineRunCompletedAfterHandler Handler { get; }

        public Engine(string followerYaml)
        {
            var repo = Substitute.For<IPipelineRepository>();
            var after = Substitute.For<IPipelineAfterTriggerRepository>();
            RunService.TriggerChainedRunAsync(Arg.Any<int>(), Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
                .Returns(PipelineChainedRunOutcome.Started(new PipelineRunDto { Id = 500 }));
            after.GetRunPipelineAsync(UpstreamRunId, Arg.Any<CancellationToken>())
                .Returns(new PipelineAfterIdentity(10, "astranya-nightly", 3, "Astranya", Organization));
            after.GetFollowersAsync(Organization, Arg.Any<CancellationToken>())
                .Returns([new PipelineAfterFollower(Ats, "ats-nightly", "Ats", followerYaml)]);
            repo.GetPipelineRunWithPipelineAsync(UpstreamRunId, Arg.Any<CancellationToken>()).Returns(new PipelineRun
            {
                Id = UpstreamRunId,
                BuildNumber = 15,
                PipelineId = 10,
                AdditionalVariablesJson = "{}",
                Pipeline = new Pipeline { Id = 10, Name = "astranya-nightly" }
            });
            Handler = new PipelineRunCompletedAfterHandler(repo, after, Substitute.For<IPipelineAutoTriggerRepository>(), RunService,
                NullLogger<PipelineRunCompletedAfterHandler>.Instance, Audit, Clock);
        }

        public Task EndAtAsync(DateTime utc, PipelineStatus status = PipelineStatus.Success)
        {
            Clock.SetUtcNow(new DateTimeOffset(utc, TimeSpan.Zero));
            return Handler.HandleAsync(new PipelineRunCompletedEvent(UpstreamRunId, status), Ct);
        }
    }

    [Theory]
    [InlineData(PipelineStatus.Success)]
    [InlineData(PipelineStatus.Failed)]
    public async Task AChainedNightly_StartsWhenItsPredecessorEnds_InsideTheWindow(PipelineStatus status)
    {
        var engine = new Engine(AtsYaml);

        // astranya-nightly ends at 05:12 UTC, 06:12 Paris, before 06:30.
        await engine.EndAtAsync(new DateTime(2026, 12, 21, 5, 12, 0, DateTimeKind.Utc), status);

        await engine.RunService.Received(1).TriggerChainedRunAsync(Ats, Arg.Any<Dictionary<string, string>>(),
            Arg.Any<CancellationToken>(), PipelineRunCompletedAfterHandler.IdempotencyKey(UpstreamRunId, Ats));
        await engine.Audit.DidNotReceive().LogAsync(PipelineRunCompletedAfterHandler.SkippedOutsideWindowAction,
            Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PastTheBound_TheNightIsSkipped_WithItsVisibleReason_AndNoFailedRun()
    {
        var engine = new Engine(AtsYaml);

        // Ends at 06:34 UTC = 07:34 Paris: the follower would start in the daytime.
        await engine.EndAtAsync(new DateTime(2026, 12, 21, 6, 34, 0, DateTimeKind.Utc));

        await engine.RunService.DidNotReceiveWithAnyArgs().TriggerChainedRunAsync(default, default!, Ct, default);
        await engine.RunService.DidNotReceiveWithAnyArgs().RecordRefusedAutomatedLaunchAsync(default, default!, default!, default!, Ct);
        await engine.Audit.Received(1).LogAsync(PipelineRunCompletedAfterHandler.SkippedOutsideWindowAction, "Pipeline", Ats,
            Arg.Is<string?>(details => details!.Contains("ats-nightly | after astranya-nightly #15", StringComparison.Ordinal)
                && details.Contains("it would start at 07:34 Europe/Paris, outside its night window 18:30-06:30", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFollowerWithoutWindow_StillStartsAtAnyHour()
    {
        var engine = new Engine("name: ats-nightly\ntrigger: after\nafter:\n  project: Astranya\n  pipeline: astranya-nightly\n" + Stages);

        await engine.EndAtAsync(new DateTime(2026, 12, 21, 13, 0, 0, DateTimeKind.Utc));

        await engine.RunService.Received(1).TriggerChainedRunAsync(Ats, Arg.Any<Dictionary<string, string>>(),
            Arg.Any<CancellationToken>(), Arg.Any<string?>());
    }

    // ---------------------------------------------------------------- the planner

    [Fact]
    public void ThePlanner_DrawsNoOccurrencePastTheBound_AndItsNextRunIsTheFirstInside()
    {
        // astranya-nightly: Monday at 04:30 UTC (2 h, ends 06:30 UTC = 07:30 Paris, past 06:30) and Saturday at 01:30 UTC
        // (ends 03:30 UTC = 04:30 Paris, inside).
        var monday = new DateTime(2026, 12, 21, 4, 30, 0, DateTimeKind.Utc);
        var saturday = new DateTime(2026, 12, 26, 1, 30, 0, DateTimeKind.Utc);
        var astranya = new ScheduledTaskDto
        {
            PipelineId = 1,
            PipelineName = "astranya-nightly",
            Enabled = true,
            DurationMinutes = 120,
            NextRunUtc = monday,
            Occurrences = [new() { StartUtc = monday, EndUtc = monday.AddHours(2) }, new() { StartUtc = saturday, EndUtc = saturday.AddHours(2) }]
        };
        var ats = new ScheduledTaskDto
        {
            PipelineId = 2,
            PipelineName = "ats-nightly",
            Enabled = true,
            DurationMinutes = 9,
            AfterPipelineName = "astranya-nightly",
            AfterProjectName = "Astranya",
            AfterNotAfter = "06:30",
            AfterTimeZone = "Europe/Paris"
        };

        var drawn = PipelineSchedulePlanChains.Resolve([(astranya, "Astranya"), (ats, "Ats")])[1];

        Assert.Equal([saturday.AddHours(2)], drawn.Occurrences.Select(occurrence => occurrence.StartUtc));
        Assert.Equal(saturday.AddHours(2), drawn.NextRunUtc);
        // The night it skips is listed, so that the planner says why nothing is drawn there.
        Assert.Equal([monday.AddHours(2)], drawn.ExcludedStartsUtc);
    }

    [Fact]
    public void ThePlannersStartAfterEditor_KeepsTheNightWindow()
    {
        var edited = PipelineAfterYamlEditor.SetAfter(AtsYaml, "Atlas", "atlas-nightly", "success");

        Assert.True(edited.Succeeded, edited.Error);
        var after = Parse(edited.Yaml!).After!;
        Assert.Equal(("Atlas", "atlas-nightly", "success"), (after.Project, after.Pipeline, after.When));
        Assert.Equal(("06:30", "Europe/Paris"), (after.NotAfter, after.TimeZone));
    }
}
