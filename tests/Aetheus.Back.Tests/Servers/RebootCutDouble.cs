// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// The real <see cref="ServerRebootWorkCutter"/> over doubles of the run and task cancellations, which write in the same
/// database the states the real ones leave. The real cancellation is exercised on PostgreSQL by
/// <c>ServerRebootCutIntegrationTests</c>.
/// </summary>
internal sealed class RebootCutDouble(
    AppDbContext db, TimeProvider clock, List<(int RunId, string Reason)>? cancelled = null) : IServerRebootRunCanceller
{
    public List<(int RunId, string Reason)> Cancelled { get; } = cancelled ?? [];

    /// <summary>The runs whose cancellation fails.</summary>
    public HashSet<int> Broken { get; } = [];

    public static ServerRebootWorkCutter For(AppDbContext db, TimeProvider clock) => new RebootCutDouble(db, clock).Cutter();

    public ServerRebootWorkCutter Cutter(IAuditService? audit = null, ILogger<ServerRebootWorkCutter>? logger = null)
    {
        var tasks = Substitute.For<ITaskService>();
        tasks.CancelTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => CancelTasksAsync(task => task.Id == call.ArgAt<int>(0), call.ArgAt<CancellationToken>(1)));
        var services = new ServiceCollection().AddSingleton<IServerRebootRunCanceller>(this).AddSingleton(tasks).BuildServiceProvider();
        return new ServerRebootWorkCutter(new ServerRebootRepository(db), services.GetRequiredService<IServiceScopeFactory>(),
            audit ?? Substitute.For<IAuditService>(), logger ?? NullLogger<ServerRebootWorkCutter>.Instance);
    }

    public async Task<bool> CancelAsync(int runId, string reason, CancellationToken ct)
    {
        if (Broken.Contains(runId)) throw new InvalidOperationException("The run cannot be cancelled.");
        Cancelled.Add((runId, reason));
        await CancelTasksAsync(task => task.PipelineRunId == runId, ct);
        return true;
    }

    private async Task<bool> CancelTasksAsync(System.Linq.Expressions.Expression<Func<ServerTask, bool>> which, CancellationToken ct)
    {
        var open = await db.Tasks.Where(which).Where(task => task.Status == TaskExecutionStatus.Pending
            || task.Status == TaskExecutionStatus.Assigned || task.Status == TaskExecutionStatus.Running).ToListAsync(ct);
        open.ForEach(task => (task.Status, task.CompletedAt) = (TaskExecutionStatus.Cancelled, clock.GetUtcNow().UtcDateTime));
        await db.SaveChangesAsync(ct);
        return open.Count > 0;
    }
}
