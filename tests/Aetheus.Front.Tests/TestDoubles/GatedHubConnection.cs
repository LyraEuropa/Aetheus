// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Front.Tests.TestDoubles;

/// <summary>Hands out one <see cref="GatedHubConnection"/> per <see cref="Create"/>, in order.</summary>
internal sealed class GatedHubConnectionFactory(AuthStateProvider auth) : HubConnectionFactory(
    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ApiBaseUrl"] = "http://test" }).Build(),
    auth,
    NullLogger<AuthDelegatingHandler>.Instance)
{
    private readonly List<GatedHubConnection> _created = [];
    private readonly StateSignal _creations = new();

    public IReadOnlyList<GatedHubConnection> Created
    {
        get { lock (_created) return [.. _created]; }
    }

    /// <summary>Completes once the <paramref name="index"/>-th connection (0-based) was asked to start.</summary>
    public Task WhenStartingAsync(int index) =>
        _creations.WhenAsync(() => Created.Count > index && Created[index].StartRequested, $"connection {index} starting");

    public override HubConnection Create(string hubPath, IRetryPolicy? retryPolicy = null)
    {
        var connection = new GatedHubConnection(hubPath, _creations.Pulse);
        lock (_created) _created.Add(connection);
        _creations.Pulse();
        return connection;
    }
}

/// <summary>
/// A connection whose start waits until the test releases it, as a real start does while the negotiation
/// and the transport are on their way. It records the invocations and whether it was disposed, so a test can
/// leave or re-parameterise a page while the start is pending and see what the page did with it afterwards.
/// </summary>
internal sealed class GatedHubConnection(string hubPath, Action changed) : HubConnection(
    new UnusedConnectionFactory(),
    new JsonHubProtocol(),
    new UriEndPoint(new Uri($"http://test/hubs/{hubPath}")),
    new ServiceCollection().BuildServiceProvider(),
    NullLoggerFactory.Instance)
{
    private readonly TaskCompletionSource _start = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<(string Method, object?[] Args)> _invoked = [];
    private int _startRequested;

    /// <summary>What the server answers to an invocation it refuses; null accepts every one.</summary>
    public Exception? Refusal { get; set; }

    private int _disposed;

    public bool StartRequested => Volatile.Read(ref _startRequested) == 1;
    public bool Disposed => Volatile.Read(ref _disposed) == 1;

    public IReadOnlyList<(string Method, object?[] Args)> Invoked
    {
        get { lock (_invoked) return [.. _invoked]; }
    }

    /// <summary>Lets the pending start complete.</summary>
    public void ReleaseStart() => _start.TrySetResult();

    public override Task StartAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _startRequested, 1);
        changed();
        return _start.Task.WaitAsync(cancellationToken);
    }

    public override Task<object?> InvokeCoreAsync(
        string methodName, Type returnType, object?[] args, CancellationToken cancellationToken = default)
    {
        lock (_invoked) _invoked.Add((methodName, args));
        changed();
        return Refusal is { } refusal ? Task.FromException<object?>(refusal) : Task.FromResult<object?>(null);
    }

    public override async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        changed();
        await base.DisposeAsync();
    }

    private sealed class UnusedConnectionFactory : IConnectionFactory
    {
        public ValueTask<ConnectionContext> ConnectAsync(EndPoint endpoint, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The gated hub connection never opens a transport.");
    }
}
