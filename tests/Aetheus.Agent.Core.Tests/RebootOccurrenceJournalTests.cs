// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// rb23: a database restored by hand from a copy older than the reboot order gives that order again, and nothing on the backend
/// remembers the first one. The host does, on its own disk. The real executor and the real journal run over a temporary
/// directory; the shell runner is substituted, so no command is ever run and nothing is rebooted.
/// </summary>
public sealed class RebootOccurrenceJournalTests : IDisposable
{
    private static readonly DateTime Occurrence = new(2026, 12, 21, 1, 5, 0, DateTimeKind.Utc);

    private readonly string _workDirectory = Path.Combine(Path.GetTempPath(), "zz-reboot-journal-" + Guid.NewGuid().ToString("N"));
    private readonly IShellRunner _shell = Substitute.For<IShellRunner>();
    private readonly IRebootOrderConfirmer _confirmer = Substitute.For<IRebootOrderConfirmer>();
    private readonly IHostPackageActivityProbe _packages = Substitute.For<IHostPackageActivityProbe>();

    public RebootOccurrenceJournalTests()
    {
        _confirmer.ConfirmAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new RebootOrderConfirmationDto { Allowed = true });
        _packages.ReadAsync(Arg.Any<CancellationToken>()).Returns(HostPackageState.NotRead);
        _shell.RunExecAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(new ShellExecResult(0, string.Empty, string.Empty));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_workDirectory)) Directory.Delete(_workDirectory, recursive: true);
    }

    private RebootOccurrenceJournal Journal(string? bootId) => new(
        Options.Create(new AetheusAgentOptions { WorkDirectory = _workDirectory }), () => bootId, NullLogger<RebootOccurrenceJournal>.Instance);

    /// <summary>An order executed by a new agent process, on the host boot <paramref name="bootId"/>. Null: it was not refused.</summary>
    private async Task<string?> ExecuteAsync(DateTime occurrence, string? bootId, int taskId = 42)
    {
        var executor = new ServerRebootOperationExecutor(
            _shell, _confirmer, _packages, Journal(bootId), NullLogger<ServerRebootOperationExecutor>.Instance);
        var result = await executor.RebootAsync(new Dictionary<string, string>
        {
            ["AETHEUS_TASK_ID"] = taskId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [ServerRebootOrder.OccurrenceEnvVar] = occurrence.ToString("o"),
            [ServerRebootOrder.NotAfterEnvVar] = occurrence.AddHours(4).ToString("o")
        }, (_, _) => Task.CompletedTask, Ct);
        return result.FailureReason;
    }

    private int Commands() => _shell.ReceivedCalls().Count();

    [Theory]
    [InlineData("boot-2", nameof(RebootOrderRefusal.AlreadyRebooted))]
    [InlineData("boot-1", nameof(RebootOrderRefusal.RebootAlreadyRun))] // the host is going down, or its reboot did nothing
    [InlineData(null, nameof(RebootOrderRefusal.RebootAlreadyRun))] // nothing says whether it started again
    public async Task An_occurrence_already_run_is_refused_by_the_next_process_even_when_the_backend_confirms_it(string? bootId, string refusal)
    {
        Assert.Null(await ExecuteAsync(Occurrence, "boot-1"));

        Assert.Equal(refusal, await ExecuteAsync(Occurrence, bootId, taskId: 7));

        Assert.Equal(1, Commands());
    }

    [Fact]
    public async Task The_next_night_is_another_occurrence()
    {
        Assert.Null(await ExecuteAsync(Occurrence, "boot-1"));

        Assert.Null(await ExecuteAsync(Occurrence.AddDays(1), "boot-2"));

        Assert.Equal(2, Commands());
    }

    /// <summary>A refused order never reached the command: the same occurrence may be ordered again, as the backend does.</summary>
    [Fact]
    public async Task An_order_refused_before_the_command_is_not_recorded()
    {
        _packages.ReadAsync(Arg.Any<CancellationToken>()).Returns(new HostPackageState(false, "the dpkg lock is held", null), HostPackageState.NotRead);
        Assert.Equal(nameof(RebootOrderRefusal.PackagesInstalling), await ExecuteAsync(Occurrence, "boot-1"));

        Assert.Null(await ExecuteAsync(Occurrence, "boot-1"));

        Assert.Equal(1, Commands());
    }

    [Fact]
    public async Task The_occurrence_is_on_the_disk_before_the_command_runs()
    {
        var recorded = RebootOccurrenceState.NotRun;
        _shell.RunExecAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(_ =>
            {
                recorded = Journal("boot-1").Read(Occurrence);
                return new ShellExecResult(0, string.Empty, string.Empty);
            });

        Assert.Null(await ExecuteAsync(Occurrence, "boot-1"));

        Assert.Equal(RebootOccurrenceState.CommandRun, recorded);
    }

    /// <summary>A damaged record costs the night, not every one after it.</summary>
    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    public async Task A_damaged_record_refuses_once(string content)
    {
        Directory.CreateDirectory(_workDirectory);
        await File.WriteAllTextAsync(Journal(null).RecordPath, content, Ct);

        Assert.Equal(nameof(RebootOrderRefusal.RebootRecordUnavailable), await ExecuteAsync(Occurrence, "boot-1"));
        Assert.Equal(0, Commands());

        Assert.Null(await ExecuteAsync(Occurrence.AddDays(1), "boot-1"));
    }

    [Fact]
    public async Task A_reboot_that_cannot_be_recorded_is_not_run()
    {
        await File.WriteAllTextAsync(_workDirectory, "a file where the work directory should be", Ct);
        try
        {
            Assert.Equal(nameof(RebootOrderRefusal.RebootRecordUnavailable), await ExecuteAsync(Occurrence, "boot-1"));
            Assert.Equal(0, Commands());
        }
        finally
        {
            File.Delete(_workDirectory);
        }
    }
}
