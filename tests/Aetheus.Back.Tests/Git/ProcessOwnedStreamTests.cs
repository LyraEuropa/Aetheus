// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using Aetheus.Back.Components.Git;
using Microsoft.Extensions.Logging;

namespace Aetheus.Back.Tests;

/// <summary>
/// O-39f: <see cref="ProcessOwnedStream"/> is disposed twice in the ordinary case (a StreamReader closes it, then
/// the caller's using), and a caller may mix Dispose and DisposeAsync. Only the first call tears the git child
/// down; the later ones must neither throw on the disposed Process nor close the pipe a second time.
/// A real, long-lived git child (<c>git cat-file --batch</c> waiting on its stdin) is used.
/// </summary>
public sealed class ProcessOwnedStreamTests
{
    [Fact]
    public async Task DisposedTwiceThenAsync_TearsTheProcessDownOnce_AndNeverThrows()
    {
        var logger = new RecordingLogger<ProcessOwnedStreamTests>();
        using var process = Process.Start(new ProcessStartInfo("git")
        {
            ArgumentList = { "cat-file", "--batch" },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        // A second handle on the same child: the stream disposes its own, whose state can no longer be read after.
        using var probe = Process.GetProcessById(process.Id);
        Assert.False(probe.HasExited);

        var inner = new DisposeCountingStream(process.StandardOutput.BaseStream);
        var stream = new ProcessOwnedStream(process, inner, logger);

        stream.Dispose();
        stream.Dispose();
        await stream.DisposeAsync();

        Assert.Equal(1, inner.DisposeCount);
        Assert.True(probe.WaitForExit(10_000), "the git child must be killed by the first Dispose");
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    private sealed class DisposeCountingStream(Stream inner) : Stream
    {
        public int DisposeCount { get; private set; }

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
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCount++;
                inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
