// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Operations;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// The C# complexity step reads every source of the workspace. A source it cannot read is left out of the report,
/// and the task log says which one and why: a report silently computed on fewer files would look complete.
/// </summary>
public sealed class PipelineQualitySourceLoadTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aetheus-quality-sources-").FullName;
    private readonly OutputLog _log = new();

    public void Dispose() => TestDirectories.Delete(_dir);

    [Fact]
    public async Task AnUnreadableSource_IsLeftOut_AndTheTaskLogSaysWhichOneAndWhy()
    {
        var readable = Path.Combine(_dir, "Readable.cs");
        var locked = Path.Combine(_dir, "Locked.cs");
        await File.WriteAllTextAsync(readable, "class Readable {}", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(locked, "class Locked {}", TestContext.Current.CancellationToken);
        Task<string> Read(string path, CancellationToken ct) => path == locked
            ? Task.FromException<string>(new IOException("being used by another process"))
            : File.ReadAllTextAsync(path, ct);

        var load = await PipelineQualityPublisher.LoadSourcesAsync(
            _dir, _log.Write, TestContext.Current.CancellationToken, Read);

        Assert.Null(load.Failure);
        var source = Assert.Single(load.Sources);
        Assert.Equal(readable, source.Path);
        Assert.True(_log.Has($"C# analysis left out the unreadable source {locked}: being used by another process", TaskLogLevel.Warning));
    }
}
