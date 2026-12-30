// SPDX-License-Identifier: EUPL-1.2
using System.Buffers.Binary;
using Microsoft.Extensions.Logging;
using OpenTelemetry;

namespace Aetheus.Telemetry;

/// <summary>Removes how long each span lasted from an OTLP trace request about to leave. The last step before the
/// network, on the serialised copy: the spans of the process are not touched. A message it cannot read is not sent;
/// <paramref name="unreadable"/> says so.</summary>
internal sealed class SpanDurationHandler(HttpMessageHandler inner, UnreadableTraceNotice unreadable)
    : DelegatingHandler(inner)
{
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is { } content)
        {
            using var message = new MemoryStream();
            content.CopyTo(message, context: null, cancellationToken);
            request.Content = WithoutDurations(content, message);
        }
        return base.Send(request, cancellationToken);
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.Content is { } content)
        {
            using var message = new MemoryStream();
            await content.CopyToAsync(message, cancellationToken).ConfigureAwait(false);
            request.Content = WithoutDurations(content, message);
        }
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private ByteArrayContent WithoutDurations(HttpContent original, MemoryStream message)
    {
        var bytes = message.ToArray();
        try
        {
            SpanDurations.Remove(bytes);
        }
        catch (Exception exception) when (exception
            is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            // Rethrown: the exporter then counts the batch as failed. It reports that to its EventSource only.
            unreadable.Write();
            throw;
        }
        var content = new ByteArrayContent(bytes);
        foreach (var header in original.Headers)
            content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        original.Dispose();
        return content;
    }
}

/// <summary>Tells the host that failed operations did not reach Aetheus because their message could not be read. Once an
/// hour at most, and nothing of the message. The warning is a log: it never comes back through the traces.</summary>
internal sealed class UnreadableTraceNotice(TimeProvider time)
{
    internal static readonly TimeSpan Period = TimeSpan.FromHours(1);

    private readonly Lock _sync = new();
    private DateTimeOffset _nextAt = DateTimeOffset.MinValue;

    /// <summary>Set once the host has a logging factory; a notice with no logger is not written.</summary>
    internal ILogger? Logger { get; set; }

    internal void Write()
    {
        lock (_sync)
        {
            var now = time.GetUtcNow();
            if (now < _nextAt)
                return;
            _nextAt = now + Period;
        }

        // Written from inside an export, where the SDK suppresses instrumentation and its log provider drops every log.
        using var scope = SuppressInstrumentationScope.Begin(false);
        Logger?.LogWarning(
            "Aetheus telemetry: a batch of failed operations could not be read to remove its durations and was not sent to Aetheus. Not repeated for {PeriodMinutes} minutes",
            Period.TotalMinutes);
    }
}

/// <summary>The times of the spans in a serialised <c>ExportTraceServiceRequest</c>. They are fixed-width fields, so
/// they are replaced in place. Field numbers are those of <c>opentelemetry-proto</c>. A message that does not read as
/// one throws: it is then not sent.</summary>
internal static class SpanDurations
{
    private const int ResourceSpans = 1;
    private const int ScopeSpans = 2;
    private const int Spans = 2;
    private const int StartTime = 7;
    private const int EndTime = 8;
    private const int Events = 11;
    private const int EventTime = 1;

    /// <summary>Every span starts, ends and has all its events at one instant, the last known of its start and its
    /// events: neither its own times nor those of its events give a duration.</summary>
    internal static void Remove(Span<byte> request)
    {
        var resources = new Fields(request);
        while (resources.Next(ResourceSpans))
        {
            var scopes = new Fields(resources.Value);
            while (scopes.Next(ScopeSpans))
            {
                var spans = new Fields(scopes.Value);
                while (spans.Next(Spans))
                    WriteTimes(spans.Value, LastInstant(spans.Value));
            }
        }
    }

    private static ulong LastInstant(Span<byte> span)
    {
        var instant = 0UL;
        var fields = new Fields(span);
        while (fields.Next())
        {
            if (fields.Number == StartTime)
                instant = Math.Max(instant, BinaryPrimitives.ReadUInt64LittleEndian(fields.Value));
            if (fields.Number != Events)
                continue;
            var occurrence = new Fields(fields.Value);
            while (occurrence.Next(EventTime))
                instant = Math.Max(instant, BinaryPrimitives.ReadUInt64LittleEndian(occurrence.Value));
        }
        return instant;
    }

    private static void WriteTimes(Span<byte> span, ulong instant)
    {
        var fields = new Fields(span);
        while (fields.Next())
        {
            if (fields.Number is StartTime or EndTime)
                BinaryPrimitives.WriteUInt64LittleEndian(fields.Value, instant);
            if (fields.Number != Events)
                continue;
            var occurrence = new Fields(fields.Value);
            while (occurrence.Next(EventTime))
                BinaryPrimitives.WriteUInt64LittleEndian(occurrence.Value, instant);
        }
    }

    /// <summary>Walks the fields of one protobuf message; <see cref="Value"/> is the message's own memory.</summary>
    private ref struct Fields(Span<byte> message)
    {
        private readonly Span<byte> _message = message;
        private int _position;

        internal int Number { get; private set; }

        internal Span<byte> Value { get; private set; }

        internal bool Next(int number)
        {
            while (Next())
            {
                if (Number == number)
                    return true;
            }
            return false;
        }

        internal bool Next()
        {
            if (_position == _message.Length)
                return false;
            var tag = Varint();
            Number = (int)(tag >> 3);
            var start = _position;
            switch (tag & 7)
            {
                case 0:
                    Varint();
                    Value = _message[start.._position];
                    break;
                case 1:
                    Take(sizeof(ulong));
                    break;
                case 2:
                    Take(checked((int)Varint()));
                    break;
                case 5:
                    Take(sizeof(uint));
                    break;
                default:
                    throw new InvalidDataException($"Unexpected protobuf wire type {tag & 7} in a trace request.");
            }
            return true;
        }

        private void Take(int length)
        {
            Value = _message.Slice(_position, length);
            _position += length;
        }

        private ulong Varint()
        {
            var value = 0UL;
            for (var shift = 0; shift < 64; shift += 7)
            {
                var current = _message[_position++];
                value |= (ulong)(current & 0x7F) << shift;
                if (current < 0x80)
                    return value;
            }
            throw new InvalidDataException("Unexpected protobuf number in a trace request.");
        }
    }
}
