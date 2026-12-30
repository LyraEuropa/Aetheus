// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Servers;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// User decision of 2026-12-22, over whole simulated nights: whatever the clock of the agent, the duration of the reboot, the
/// fate of its result, the word of the host and the state of the backend, one occurrence never reboots its host twice, and
/// how it ended is said.
/// </summary>
public sealed class ServerRebootSimulatedNightsTests
{
    private const int NightsPerBackend = 90;

    public enum Backend
    {
        Alone,

        /// <summary>It runs on the rebooted host: down with it, back with an empty memory.</summary>
        OnTheRebootedHost,

        /// <summary>Worse than production, where a PostgreSQL lease lets one backend at a time run the scheduler: here two of them
        /// run every pass, on what both read before either wrote. Each may then say the same end, so the alert may come twice.</summary>
        Two
    }

    private enum Report
    {
        Received,

        /// <summary>The report of the result failed, the one of that failure did not.</summary>
        ToolError,
        Lost
    }

    /// <param name="HostWord">What the first process after the reboot says of its host; false: wrongly (an agent older than the
    /// journal fix); null: nothing it can compare.</param>
    private sealed record Night(int AgentAheadMinutes, int RebootMinutes, Report Report, bool? HostWord, Backend Backend)
    {
        /// <summary>The strides share no factor with what they run through: 90 nights meet every clock, every duration, and every
        /// fate of the result with every word of the host.</summary>
        public static Night Number(int i, Backend backend) => new((i * 37 % 61) - 30, (i * 7 % 20) + 1, (Report)(i % 3),
            (i / 3 % 4) switch { 0 or 1 => true, 2 => false, _ => null }, backend);

        public bool Expects((int Reboots, RebootScheduleOutcome Outcome, RebootSkipReason Reason, int Alerts) end) => HostWord == true
            ? end == (1, RebootScheduleOutcome.Rebooted, RebootSkipReason.None, 0)
            : (end.Reboots, end.Outcome, end.Reason) == (1, RebootScheduleOutcome.Skipped,
                  HostWord == false ? RebootSkipReason.NotRebooted : RebootSkipReason.RebootUnknown)
              && (end.Alerts == 1 || (Backend == Backend.Two && end.Alerts == 2));
    }

    /// <summary>Clock of the agent from -30 to +30 minutes, reboot from 1 to 20 minutes.</summary>
    [Theory]
    [InlineData(Backend.Alone)]
    [InlineData(Backend.OnTheRebootedHost)]
    [InlineData(Backend.Two)]
    public async Task A_host_is_rebooted_once_a_night_and_the_end_of_its_reboot_is_said(Backend backend)
    {
        List<string> wrong = [];
        for (var i = 0; i < NightsPerBackend; i++)
        {
            var night = Night.Number(i, backend);
            using var host = new SimulatedHost(night);
            var end = await host.RunAsync();
            if (!night.Expects(end)) wrong.Add($"{night}: {end}");
        }

        Assert.Equal(string.Empty, string.Join('\n', wrong));
    }

    /// <summary>A night of one host and its agent, half a minute at a time while the reboot may happen.</summary>
    private sealed class SimulatedHost(Night night) : ServerRebootOrderTestBase
    {
        private readonly List<AppDbContext> _backends = [];
        private int _vps;
        private int _reboots;
        private string _session = Session;
        private DateTime? _backAt;
        private (int Order, DateTime StartedAt)? _open;

        public async Task<(int Reboots, RebootScheduleOutcome Outcome, RebootSkipReason Reason, int Alerts)> RunAsync()
        {
            _vps = await SeedAsync();
            for (var now = Reboot; now < Reboot.AddHours(5); now += now < Reboot.AddMinutes(40) ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(8))
            {
                At(now);
                if (now >= _backAt) await HostIsBackAsync(now);
                if (_backAt is not null && night.Backend == Backend.OnTheRebootedHost) continue;
                if (_open is { } open && now > open.StartedAt.AddSeconds(130))
                {
                    await EndAsync(open.Order, now, TaskExecutionStatus.Timeout);
                    _open = null;
                }

                if (_backAt is null) await AgentAsync(now);
                await SchedulersAsync(now);
            }

            var schedule = await ScheduleAsync();
            return (_reboots, schedule.LastOutcome, schedule.SkipReason, Alerts().Count);
        }

        private async Task HostIsBackAsync(DateTime now)
        {
            if (night.Backend == Backend.OnTheRebootedHost) RestartBackend();
            _session = await ComeBackAsync(_vps, now, night.HostWord);
            _backAt = null;
            if (_open is not { } open) return;
            await EndAsync(open.Order, now, TaskExecutionStatus.Failed, TaskFailureCodes.AgentSessionReplaced);
            _open = null;
        }

        private async Task AgentAsync(DateTime now)
        {
            await ReadHostAsync(_vps, now, agentAheadMinutes: night.AgentAheadMinutes);
            foreach (var task in await ClaimTasksAsync(_vps, _session))
            {
                if (!await ConfirmAsync(_vps, task.Id))
                {
                    await RefuseAsync(task.Id, now, RebootOrderRefusal.NotTheCurrentOrder);
                    continue;
                }

                _reboots++;
                _backAt = now.AddMinutes(night.RebootMinutes);
                await ReportAsync(task.Id, now);
            }
        }

        private async Task ReportAsync(int order, DateTime now)
        {
            switch (night.Report)
            {
                case Report.Received:
                    await EndAsync(order, now, TaskExecutionStatus.Success);
                    break;
                case Report.ToolError:
                    await EndAsync(order, now, TaskExecutionStatus.Failed, TaskFailureCodes.ToolError, "its result could not be reported");
                    break;
                default:
                    await ChangeAsync(order, task => (task.Status, task.StartedAt) = (TaskExecutionStatus.Running, now));
                    _open = (order, now);
                    break;
            }
        }

        private async Task SchedulersAsync(DateTime now)
        {
            if (night.Backend != Backend.Two)
            {
                await PassAsync(now);
                return;
            }

            if (_backends.Count == 0) _backends.AddRange([NewContext(), NewContext()]);
            foreach (var backend in _backends)
                _ = await backend.ServerRebootSchedules.ToListAsync(Ct);
            foreach (var backend in _backends)
            {
                await RunSchedulerAsync(backend);
                backend.ChangeTracker.Clear();
            }
        }
    }
}
