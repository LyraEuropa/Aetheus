// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Npgsql;
using NSubstitute;

namespace Aetheus.Back.Tests.Git;

/// <summary>What a wait for a mirror's lock that never ends becomes; the lock itself is PostgreSQL's
/// (<c>ExternalRepoSyncIntegrationTests</c>).</summary>
public sealed class ExternalMirrorGateTests
{
    private readonly IPostgresLeaderLease _lease = Substitute.For<IPostgresLeaderLease>();

    [Fact]
    public async Task ALockThatIsNeverFree_IsAConflict_AndNothingRan()
    {
        var ran = false;
        _lease.RunSerializedAsync(Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(WaitEnded()));

        var error = await Assert.ThrowsAsync<ConflictException>(() => new ExternalMirrorGate(_lease).RunAsync(
            7, _ => Task.FromResult(ran = true), TestContext.Current.CancellationToken));

        Assert.Contains("still running", error.Message, StringComparison.Ordinal);
        Assert.False(ran);
        await _lease.Received(ExternalMirrorGate.MaxWaits).RunSerializedAsync(
            "aetheus:external-mirror:7", Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ATimeoutOfTheOperationItself_IsItsOwnFailure_AndIsNotRunAgain()
    {
        var runs = 0;
        var gate = new ExternalMirrorGate(LeaderLeaseDouble.Leader());

        await Assert.ThrowsAsync<NpgsqlException>(() => gate.RunAsync<int>(
            7, _ => { runs++; throw WaitEnded(); }, TestContext.Current.CancellationToken));

        Assert.Equal(1, runs);
    }

    private static NpgsqlException WaitEnded() => new("Exception while reading from stream", new TimeoutException());
}
