// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;

namespace Aetheus.Back.Components.Git;

/// <summary>
/// Hardening (#50): a read-only <see cref="Stream"/> that owns a child
/// <see cref="Process"/> so the caller's <c>using</c> block tears down the
/// process even when the consumer abandons the stream early. Used by
/// <see cref="GitLightCliService.GetBlobStreamAsync"/> to stream a blob out of
/// <c>git show</c> without leaking the child on cancellation / exception.
/// </summary>
internal sealed class ProcessOwnedStream(Process process, Stream inner, ILogger logger) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }
    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        inner.ReadAsync(buffer, offset, count, ct);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        inner.ReadAsync(buffer, ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int _disposed;

    protected override void Dispose(bool disposing)
    {
        // Disposed twice in the ordinary case (a StreamReader closes it, then the caller's using): the second call finds a
        // disposed Process, whose state can no longer be read, so only the first one tears down.
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                inner.Dispose();
            }
            catch (IOException ex)
            {
                // Expected: the pipe of a git that already ended (or was abandoned early) may fail to close.
                logger.LogDebug(ex, "The output pipe of git process {ProcessId} failed to close", process.Id);
            }
            // An exited process (the race) and a tree it may not kill are logged by GitProcessTermination.
            if (!process.HasExited)
                GitProcessTermination.Kill(process, logger);
            process.Dispose();
        }
        base.Dispose(disposing);
    }
}
