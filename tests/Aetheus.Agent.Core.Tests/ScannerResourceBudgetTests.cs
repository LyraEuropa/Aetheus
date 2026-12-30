// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Operations;

namespace Aetheus.Agent.Core.Tests;

[Collection(ProcessSpawningTestCollection.Name)]
public sealed class ScannerResourceBudgetTests
{
    [Theory]
    [InlineData("512m", 536870912)]
    [InlineData("2g", 2147483648)]
    [InlineData("1.5gb", 1610612736)]
    public void ParseMemory_UsesBinaryResourceUnits(string value, long expected)
    {
        Assert.Equal(expected, ScannerResourceBudget.ParseMemory(value));
    }

    [Fact]
    public async Task AcquireAsync_AllowsGitleaksBesideOneHeavyScanner_ButQueuesSecondHeavy()
    {
        var budget = new ScannerResourceBudget(
            ScannerResourceBudget.CandidateMemoryBytes,
            ScannerResourceBudget.CandidateCpus);
        var heavy = new ScannerManifestEntry { Key = "heavy", Memory = "2g", Cpus = "2" };
        var light = new ScannerManifestEntry { Key = "gitleaks", Memory = "512m", Cpus = "1" };
        await using var firstHeavy = await budget.AcquireAsync(heavy, TestContext.Current.CancellationToken);
        await using var gitleaks = await budget.AcquireAsync(light, TestContext.Current.CancellationToken);
        var secondHeavy = budget.AcquireAsync(heavy, TestContext.Current.CancellationToken);

        Assert.False(secondHeavy.IsCompleted);
        await firstHeavy.DisposeAsync();
        await using var admitted = await secondHeavy.WaitAsync(
            TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AcquireAsync_AReleaseAdmitsTheWaitingScannerThatFits_BehindAHeavyOneThatDoesNot()
    {
        var budget = new ScannerResourceBudget(3L * 1024 * 1024 * 1024, 7);
        var heavy = new ScannerManifestEntry { Key = "heavy", Memory = "2g", Cpus = "2" };
        var light = new ScannerManifestEntry { Key = "light", Memory = "1g", Cpus = "1" };
        await using var runningHeavy = await budget.AcquireAsync(heavy, TestContext.Current.CancellationToken);
        var runningLight = await budget.AcquireAsync(light, TestContext.Current.CancellationToken);
        var waitingHeavy = budget.AcquireAsync(heavy, TestContext.Current.CancellationToken);
        var waitingLight = budget.AcquireAsync(light, TestContext.Current.CancellationToken);

        await runningLight.DisposeAsync();

        await using var admitted = await waitingLight.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(waitingHeavy.IsCompleted);
        await runningHeavy.DisposeAsync();
        await using var last = await waitingHeavy.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AcquireAsync_AnAbandonedWaitLeavesTheQueueAndTakesNothing()
    {
        var budget = new ScannerResourceBudget(ScannerResourceBudget.CandidateMemoryBytes, ScannerResourceBudget.CandidateCpus);
        var heavy = new ScannerManifestEntry { Key = "heavy", Memory = "2g", Cpus = "2" };
        var first = await budget.AcquireAsync(heavy, TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        var abandoned = budget.AcquireAsync(heavy, cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

        await first.DisposeAsync();

        await using var next = await budget.AcquireAsync(heavy, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AcquireAsync_AFailureWhileSayingItWaits_LeavesTheQueue()
    {
        var budget = new ScannerResourceBudget(ScannerResourceBudget.CandidateMemoryBytes, ScannerResourceBudget.CandidateCpus);
        var heavy = new ScannerManifestEntry { Key = "heavy", Memory = "2g", Cpus = "2" };
        var first = await budget.AcquireAsync(heavy, TestContext.Current.CancellationToken, "heavy of run 1");
        await Assert.ThrowsAsync<IOException>(() => budget.AcquireAsync(
            heavy, TestContext.Current.CancellationToken, "heavy of run 2", () => throw new IOException("log lost")));
        Assert.Equal("heavy of run 1", budget.DescribeHolders());

        await first.DisposeAsync();

        Assert.Equal("none", budget.DescribeHolders());
    }
}
