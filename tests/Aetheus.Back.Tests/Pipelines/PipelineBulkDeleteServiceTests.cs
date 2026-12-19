// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Aetheus.Back.Tests;

/// <summary>The bulk delete runs the single delete for each picked pipeline, under the authorization asked for each one:
/// a pipeline refused, forbidden or already gone is reported and never stops the others.</summary>
public sealed class PipelineBulkDeleteServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly Func<int, CancellationToken, Task<bool>> Allowed = (_, _) => Task.FromResult(true);

    private readonly IPipelineService _pipelines = Substitute.For<IPipelineService>();
    private readonly PipelineBulkDeleteService _service;

    public PipelineBulkDeleteServiceTests() =>
        _service = new PipelineBulkDeleteService(_pipelines, NullLogger<PipelineBulkDeleteService>.Instance);

    [Fact]
    public async Task DeleteAsync_DeletesEachPickedPipelineThroughTheSingleDelete()
    {
        _pipelines.DeletePipelineAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);

        var result = await _service.DeleteAsync([1, 2, 3], Allowed, Ct);

        Assert.Equal([1, 2, 3], result.Items.Select(item => item.PipelineId));
        Assert.All(result.Items, item => Assert.Equal(PipelineBulkDeleteOutcome.Deleted, item.Outcome));
        foreach (var id in new[] { 1, 2, 3 })
            await _pipelines.Received(1).DeletePipelineAsync(id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteAsync_AForbiddenPipelineIsNeverDeleted_AndTheOthersAre()
    {
        _pipelines.DeletePipelineAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);

        var result = await _service.DeleteAsync([1, 2, 3], (id, _) => Task.FromResult(id != 2), Ct);

        Assert.Equal(
            [PipelineBulkDeleteOutcome.Deleted, PipelineBulkDeleteOutcome.Forbidden, PipelineBulkDeleteOutcome.Deleted],
            result.Items.Select(item => item.Outcome));
        await _pipelines.DidNotReceive().DeletePipelineAsync(2, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteAsync_APipelineAlreadyGone_IsReportedNotFound()
    {
        _pipelines.DeletePipelineAsync(1, Arg.Any<CancellationToken>()).Returns(false);
        _pipelines.DeletePipelineAsync(2, Arg.Any<CancellationToken>()).Returns(true);

        var result = await _service.DeleteAsync([1, 2], Allowed, Ct);

        Assert.Equal(PipelineBulkDeleteOutcome.NotFound, result.Items[0].Outcome);
        Assert.Equal(PipelineBulkDeleteOutcome.Deleted, result.Items[1].Outcome);
    }

    [Fact]
    public async Task DeleteAsync_ARefusedPipelineKeepsItsReason_AndDoesNotBlockTheOthers()
    {
        _pipelines.DeletePipelineAsync(1, Arg.Any<CancellationToken>())
            .ThrowsAsync(new ConflictException("Pipeline definition could not be deleted from the project's git repository: locked"));
        _pipelines.DeletePipelineAsync(2, Arg.Any<CancellationToken>()).Returns(true);

        var result = await _service.DeleteAsync([1, 2], Allowed, Ct);

        Assert.Equal(PipelineBulkDeleteOutcome.Refused, result.Items[0].Outcome);
        Assert.Contains("locked", result.Items[0].Reason, StringComparison.Ordinal);
        Assert.Equal(PipelineBulkDeleteOutcome.Deleted, result.Items[1].Outcome);
    }

    [Fact]
    public async Task DeleteAsync_AnUnexpectedFailure_StopsTheBatchWithoutLeakingItsText()
    {
        _pipelines.DeletePipelineAsync(1, Arg.Any<CancellationToken>()).Returns(true);
        _pipelines.DeletePipelineAsync(2, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("connection string secret"));

        var result = await _service.DeleteAsync([1, 2, 3], Allowed, Ct);

        Assert.Equal(
            [PipelineBulkDeleteOutcome.Deleted, PipelineBulkDeleteOutcome.Refused, PipelineBulkDeleteOutcome.Skipped],
            result.Items.Select(item => item.Outcome));
        Assert.DoesNotContain("secret", result.Items[1].Reason, StringComparison.Ordinal);
        await _pipelines.DidNotReceive().DeletePipelineAsync(3, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteAsync_ADuplicatedIdIsDeletedOnce()
    {
        _pipelines.DeletePipelineAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);

        var result = await _service.DeleteAsync([4, 4], Allowed, Ct);

        Assert.Single(result.Items);
        await _pipelines.Received(1).DeletePipelineAsync(4, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteAsync_ACancellationIsNotReportedAsARefusal()
    {
        _pipelines.DeletePipelineAsync(1, Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => _service.DeleteAsync([1], Allowed, Ct));
    }
}
