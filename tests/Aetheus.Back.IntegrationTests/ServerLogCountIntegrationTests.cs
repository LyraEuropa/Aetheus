// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The total of a server's log for a reader who is not a Server Admin (A1206-3 with D23-7b): it leaves out the TeamSpeak
/// lines that still show a secret, which only the text of a line tells, and yet must not read the whole table. On a real
/// PostgreSQL whose table is large enough for the planner to have the choice, with every kind of restricted task in it.
/// </summary>
public sealed class ServerLogCountIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    private const int ServerId = 1;
    private const int LinesPerTask = 100;
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly TaskLogReader ServerRead = new(SeesContainerEnvironment: false, CanWrite: false, CanAdmin: false);

    /// <summary>One task in sixty is one of these; the others are ordinary, and some of their lines hold "token=" too.</summary>
    private static readonly (OperationKind Operation, string Name, string Command)[] SpecialTasks =
    [
        (OperationKind.TeamspeakGetLogs, "TeamSpeak - logs", "/opt/teamspeak3-server_linux_amd64"),
        (OperationKind.TeamspeakServerQuery, "TeamSpeak - serverinfo", "serverinfo"),
        (OperationKind.TeamspeakServerQuery, "TeamSpeak - tokenlist", "tokenlist"),
        (OperationKind.TeamspeakServerQuery, "TeamSpeak - snapshot", "serversnapshotcreate"),
        (OperationKind.TeamspeakServerQuery, "a free name", TeamspeakQueryCommands.RedactedRaw),
        (OperationKind.None, "Docker inspect - abcdef123456", "docker inspect abcdef123456"),
        (OperationKind.DockerExecScript, "Docker exec - abcdef123456", "abcdef123456")
    ];

    [Fact]
    public async Task ThePageAndTheTotalOfAServerReadHolder_NeverScanTheLogTable()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedAsync(ct);
        // PostgreSQL sends the plan of each statement it has just run, as it ran it.
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString
            + ";Options=-c session_preload_libraries=auto_explain -c auto_explain.log_min_duration=0 -c client_min_messages=log").Options);
        await db.Database.OpenConnectionAsync(ct);
        var plans = new List<string>();
        ((NpgsqlConnection)db.Database.GetDbConnection()).Notice += (_, notice) => plans.Add(notice.Notice.MessageText);

        var (items, total) = await Repository(db).GetLogsPagedAsync(ServerId, ServerRead, 1, 50, ct: ct);

        Assert.Equal(50, items.Count);
        Assert.Equal(ExpectedIds(await LinesAsync(ct), ServerRead).Count, total);
        foreach (var plan in plans) TestContext.Current.TestOutputHelper?.WriteLine(plan);
        Assert.All(plans, plan => Assert.DoesNotContain("Seq Scan on \"TaskLogs\"", plan, StringComparison.Ordinal));
        var count = Assert.Single(plans, plan => plan.Contains("count(*)", StringComparison.Ordinal));
        Assert.Contains("Index Only Scan using \"IX_TaskLogs_TaskId_Level_Lines\"", count, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTotal_IsTheNumberOfLinesListed_ForEveryReaderAndFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedAsync(ct);
        var lines = await LinesAsync(ct);
        IReadOnlyList<GridFilter>[] filters =
        [
            [],
            [new() { Field = "Message", Operator = GridFilterOperator.Contains, Value = "token=" }],
            [new() { Field = "Level", Operator = GridFilterOperator.In, Value = nameof(TaskLogLevel.Error) }]
        ];
        TaskLogReader[] readers =
        [
            ServerRead,
            ServerRead with { SeesContainerEnvironment = true },
            ServerRead with { CanWrite = true },
            new(SeesContainerEnvironment: true, CanWrite: true, CanAdmin: false),
            new(SeesContainerEnvironment: false, CanWrite: true, CanAdmin: true),
            new(SeesContainerEnvironment: true, CanWrite: true, CanAdmin: true)
        ];
        await using var db = NewContext();

        var totals = new List<int>();
        foreach (var reader in readers)
        {
            var expected = ExpectedIds(lines, reader);
            foreach (var filter in filters)
            {
                // One page holding everything proves its own total; a short one makes the repository count.
                var (listed, _) = await Repository(db).GetLogsPagedAsync(ServerId, reader, 1, lines.Count + 1, filter, ct: ct);
                var (_, total) = await Repository(db).GetLogsPagedAsync(ServerId, reader, 1, 5, filter, ct: ct);
                Assert.True(listed.Count == total, $"{reader}, {filter.Count} filter(s): {listed.Count} lines listed, total {total}");
                Assert.True(listed.Count > 5);
                if (filter.Count == 0) Assert.Equal(expected, listed.Select(line => line.Id).ToHashSet());
                else Assert.Subset(expected, listed.Select(line => line.Id).ToHashSet());
            }
            totals.Add(expected.Count);
        }
        // Each right adds lines: no reader of the list is a copy of another one.
        Assert.Equal(totals.Count, totals.Distinct().Count());

        // The log of a retired server keeps its total.
        await db.Servers.Where(server => server.Id == ServerId)
            .ExecuteUpdateAsync(update => update.SetProperty(server => server.DeletedAt, Now.UtcDateTime), ct);
        var (_, retired) = await Repository(db).GetLogsPagedAsync(ServerId, ServerRead, 1, 5, ct: ct);
        Assert.Equal(totals[0], retired);
    }

    private static ServerRepository Repository(AppDbContext db) => new(db, new FakeTimeProvider(Now));

    private async Task<List<TaskLog>> LinesAsync(CancellationToken ct)
    {
        await using var db = NewContext();
        return await db.TaskLogs.AsNoTracking().Include(line => line.Task).Where(line => line.Task.ServerId == ServerId).ToListAsync(ct);
    }

    /// <summary>The rule told line by line, without the query under test: the task may be opened, the line is no agent
    /// directive, and nothing of a TeamSpeak line stored before the masking would be masked.</summary>
    private static HashSet<int> ExpectedIds(IEnumerable<TaskLog> lines, TaskLogReader reader) =>
    [
        .. lines.Where(line => !line.Message.StartsWith("##aetheus[", StringComparison.Ordinal)
                && TaskLogSecrecy.Allows(line.Task, reader)
                && (reader.CanAdmin || line.OriginalMessage != null || !TaskLogSecrecy.TeamspeakOutputs.Contains(line.Task.Operation)
                    || TeamspeakSecretText.Mask(line.Message) == line.Message))
            .Select(line => line.Id)
    ];

    private async Task SeedAsync(CancellationToken ct)
    {
        await ResetAndMigrateAsync();
        await using (var db = NewContext())
        {
            var organization = new Organization { Name = "Zz count", Slug = "zz-count" };
            var servers = new[] { ServerId, ServerId + 1 }
                .Select(id => new Server { Id = id, Name = "zz-" + id, Hostname = "zz-" + id, Organization = organization }).ToArray();
            db.Servers.AddRange(servers);
            for (var index = 0; index < 840; index++)
            {
                var special = index % 60 == 0 ? SpecialTasks[index / 60 % SpecialTasks.Length] : (OperationKind.None, "Build", "make");
                db.Tasks.Add(new ServerTask
                {
                    Server = servers[index % 3 == 1 ? 1 : 0],
                    Operation = special.Item1,
                    Name = special.Item2,
                    Command = special.Item3
                });
            }
            await db.SaveChangesAsync(ct);
        }

        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        // The statistics and the visibility map are written below, once and for all, not by an autovacuum passing by.
        await using (var quiet = new NpgsqlCommand("ALTER TABLE \"TaskLogs\" SET (autovacuum_enabled = false)", connection))
            await quiet.ExecuteNonQueryAsync(ct);
        // The tasks follow one another, twenty minutes apart: directives, secrets in clear, a masked line and plain ones.
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO "TaskLogs" ("TaskId", "Message", "OriginalMessage", "Level", "Timestamp")
            SELECT task."Id",
                   CASE line % 10
                       WHEN 0 THEN '##aetheus[metric] token=zz'
                       WHEN 1 THEN 'token=zz '
                       WHEN 2 THEN 'virtualserver_PASSWORD=zz '
                       WHEN 3 THEN 'token=*** '
                       ELSE 'line '
                   END || repeat('x', 200),
                   CASE WHEN line % 10 = 3 THEN 'sealed' END,
                   CASE WHEN line % 4 = 1 THEN @error ELSE @info END,
                   @now - (840 - task."Id") * interval '20 minutes' + line * interval '1 second'
            FROM "Tasks" task, generate_series(1, @lines) line
            ORDER BY task."Id", line
            """, connection))
        {
            insert.Parameters.AddWithValue("error", (int)TaskLogLevel.Error);
            insert.Parameters.AddWithValue("info", (int)TaskLogLevel.Info);
            insert.Parameters.AddWithValue("now", Now.UtcDateTime);
            insert.Parameters.AddWithValue("lines", LinesPerTask);
            await insert.ExecuteNonQueryAsync(ct);
        }
        // An index answers alone only for the pages marked visible to every transaction, as the autovacuum keeps them in
        // production. The other test classes work on the same PostgreSQL meanwhile, and a VACUUM that meets them leaves
        // pages unmarked: it is run again until the table is as production has it, or the test says that it never was.
        var attempts = 0;
        await using var vacuum = new NpgsqlCommand("VACUUM (ANALYZE) \"TaskLogs\", \"Tasks\"", connection);
        await using var visible = new NpgsqlCommand(
            "SELECT relallvisible >= relpages * 0.95 FROM pg_class WHERE oid = '\"TaskLogs\"'::regclass", connection);
        do
        {
            Assert.True(++attempts <= 120, "VACUUM never marked the pages of TaskLogs visible.");
            if (attempts > 1) await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            await vacuum.ExecuteNonQueryAsync(ct);
        }
        while (await visible.ExecuteScalarAsync(ct) is not true);
        TestContext.Current.TestOutputHelper?.WriteLine($"TaskLogs marked visible after {attempts} VACUUM.");
    }
}
