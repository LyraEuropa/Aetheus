// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Sockets;
using Aetheus.Back.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Aetheus.Back.Tests.Middleware;

/// <summary>D23-7d: a stopped or unreachable database answers 503, which a caller may retry; any other fault keeps its 500.</summary>
public sealed class DatabaseUnavailabilityTests
{
    [Fact]
    public async Task ADatabaseNobodyListensFor_Answers503WithRetryAfter()
    {
        // The real driver against a port that was just released: the exception is Npgsql's own, wrapped by EF Core's.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var context = await InvokeAsync(ct => QueryAsync($"Host=127.0.0.1;Port={port};Database=zz;Username=zz;Password=zz;Timeout=5;Pooling=false", ct));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal(DatabaseUnavailability.RetryAfterSeconds, context.Response.Headers.RetryAfter);
    }

    [Fact]
    public async Task ADatabaseThatNeverAnswersTheConnection_Answers503()
    {
        // The socket is accepted by the system and nothing ever speaks PostgreSQL: the connection timeout ends it.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var context = await InvokeAsync(ct => QueryAsync($"Host=127.0.0.1;Port={port};Database=zz;Username=zz;Password=zz;Timeout=1;Pooling=false", ct));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.AdminShutdown, 503)]
    [InlineData(PostgresErrorCodes.CrashShutdown, 503)]
    [InlineData(PostgresErrorCodes.CannotConnectNow, 503)]
    [InlineData(PostgresErrorCodes.ConnectionFailure, 503)]
    [InlineData(PostgresErrorCodes.ProtocolViolation, 500)]
    [InlineData(PostgresErrorCodes.UndefinedColumn, 500)]
    [InlineData(PostgresErrorCodes.QueryCanceled, 500)]
    public async Task TheServersOwnError_Decides(string sqlState, int expected)
    {
        var context = await InvokeAsync(_ => throw new DbUpdateException("save",
            new PostgresException("message", "FATAL", "FATAL", sqlState)));

        Assert.Equal(expected, context.Response.StatusCode);
    }

    [Fact]
    public async Task AStatementTimeoutOrAnotherServicesSocket_StaysA500()
    {
        // What Npgsql throws when a command outlives its timeout: the database answers, the statement is the fault.
        var command = await InvokeAsync(_ => throw new NpgsqlException("Exception while reading from stream", new TimeoutException()));
        var other = await InvokeAsync(_ => throw new HttpRequestException("registry", new SocketException()));

        Assert.Equal(StatusCodes.Status500InternalServerError, command.Response.StatusCode);
        Assert.Equal(StatusCodes.Status500InternalServerError, other.Response.StatusCode);
        Assert.False(command.Response.Headers.ContainsKey("Retry-After"));
    }

    private static async Task QueryAsync(string connectionString, CancellationToken ct)
    {
        await using var db = new Data.AppDbContext(new DbContextOptionsBuilder<Data.AppDbContext>().UseNpgsql(connectionString).Options);
        await db.Projects.AsNoTracking().CountAsync(ct);
    }

    private static async Task<HttpContext> InvokeAsync(Func<CancellationToken, Task> action)
    {
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        await new ErrorHandlingMiddleware(_ => action(TestContext.Current.CancellationToken), NullLogger<ErrorHandlingMiddleware>.Instance)
            .InvokeAsync(context);
        return context;
    }
}
