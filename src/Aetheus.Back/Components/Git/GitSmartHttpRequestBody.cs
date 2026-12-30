// SPDX-License-Identifier: EUPL-1.2
using System.IO.Compression;
using Microsoft.AspNetCore.Http;

namespace Aetheus.Back.Components.Git;

internal static class GitSmartHttpRequestBody
{
    /// <summary>Bound of the decompressed negotiation of a clone or fetch.</summary>
    internal const long MaximumDecompressedBytes = 512L * 1024 * 1024;

    /// <summary>The most one push may hold (decompressed bytes). The Apache in front of the API refuses a request
    /// body over its default <c>LimitRequestBody</c>, 1 GiB, which no virtual host of Aetheus changes, and git then
    /// shows only an HTTP status. Staying 24 MiB under it lets Aetheus refuse first, with its own sentence.</summary>
    internal const long MaximumPushBytes = 1000L * 1024 * 1024;

    /// <summary>How much of a refused push is still received and thrown away: git reads the answer only once it has
    /// sent everything, so closing earlier would show it a broken connection instead of the reason.</summary>
    internal const long MaximumRefusedPushBytes = 8L * 1024 * 1024 * 1024;

    public static Stream Open(HttpRequest request, long maximumDecompressedBytes) =>
        Open(request.Body, request.Headers.ContentEncoding.ToString(), maximumDecompressedBytes, request.ContentLength);

    internal static Stream Open(
        Stream body, string? contentEncoding, long maximumDecompressedBytes, long? declaredBytes = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDecompressedBytes, 1);

        if (string.IsNullOrWhiteSpace(contentEncoding)
            || string.Equals(contentEncoding.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            return new BoundedReadStream(body, maximumDecompressedBytes, declaredBytes, disposeInner: false);
        }

        if (!string.Equals(contentEncoding.Trim(), "gzip", StringComparison.OrdinalIgnoreCase))
        {
            throw new BadHttpRequestException(
                $"Unsupported Git request content encoding '{contentEncoding}'.",
                StatusCodes.Status415UnsupportedMediaType);
        }

        var gzip = new GZipStream(body, CompressionMode.Decompress, leaveOpen: true);
        return new BoundedReadStream(gzip, maximumDecompressedBytes, declaredBytes, disposeInner: true);
    }

    internal sealed class BoundedReadStream(Stream inner, long maximumBytes, long? declaredBytes, bool disposeInner) : Stream
    {
        private long _bytesRead;

        public long MaximumBytes => maximumBytes;

        /// <summary>The request announced (<c>Content-Length</c>) more than the limit: no need to read it to know.</summary>
        public bool DeclaresTooMuch => declaredBytes > maximumBytes;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                var read = inner.Read(buffer, offset, LimitCount(count));
                Record(read);
                return read;
            }
            catch (InvalidDataException ex)
            {
                throw InvalidCompressedBody(ex);
            }
        }

        public override int Read(Span<byte> buffer)
        {
            try
            {
                var read = inner.Read(buffer[..LimitCount(buffer.Length)]);
                Record(read);
                return read;
            }
            catch (InvalidDataException ex)
            {
                throw InvalidCompressedBody(ex);
            }
        }

        public override async Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            try
            {
                var read = await inner.ReadAsync(
                    buffer.AsMemory(offset, LimitCount(count)),
                    cancellationToken).ConfigureAwait(false);
                Record(read);
                return read;
            }
            catch (InvalidDataException ex)
            {
                throw InvalidCompressedBody(ex);
            }
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var read = await inner.ReadAsync(
                    buffer[..LimitCount(buffer.Length)],
                    cancellationToken).ConfigureAwait(false);
                Record(read);
                return read;
            }
            catch (InvalidDataException ex)
            {
                throw InvalidCompressedBody(ex);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && disposeInner)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (disposeInner)
                await inner.DisposeAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        private int LimitCount(int requested)
        {
            var remainingWithSentinel = maximumBytes - _bytesRead + 1;
            if (remainingWithSentinel <= 0)
                ThrowTooLarge();
            return (int)Math.Min(requested, remainingWithSentinel);
        }

        private void Record(int read)
        {
            _bytesRead += read;
            if (_bytesRead > maximumBytes)
                ThrowTooLarge();
        }

        private static void ThrowTooLarge() => throw new GitRequestTooLargeException();

        private static BadHttpRequestException InvalidCompressedBody(InvalidDataException inner) =>
            new(
                "The compressed Git request body is malformed.",
                StatusCodes.Status400BadRequest,
                inner);
    }
}
