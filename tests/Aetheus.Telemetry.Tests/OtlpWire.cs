// SPDX-License-Identifier: EUPL-1.2
using System.Buffers.Binary;
using System.Text;

namespace Aetheus.Telemetry.Tests;

/// <summary>Reads the few fields of the OTLP protobuf requests the export tests assert on, straight from the bytes
/// the package sends. Field numbers are those of <c>opentelemetry-proto</c>.</summary>
internal static class OtlpWire
{
    internal sealed record Point(string Meter, string Metric, IReadOnlyDictionary<string, string> Attributes, double Count);

    internal sealed record Span(
        string Id, string Name, ulong Start, ulong End, IReadOnlyDictionary<string, string> Attributes, IReadOnlyList<ulong> EventTimes);

    internal sealed record Log(string Category, string Body, IReadOnlyDictionary<string, string> Attributes);

    internal static IEnumerable<Point> Metrics(byte[] request)
    {
        foreach (var scope in Children(request, 1).SelectMany(resource => Children(resource, 2)))
        {
            var meter = Text(Children(scope, 1).Single(), 1);
            foreach (var metric in Children(scope, 2))
            {
                var name = Text(metric, 1);
                // Gauge (5) and sum (7) carry number points, histograms (9) and exponential ones (10) a count.
                foreach (var data in Fields(metric).Where(field => field.Number is 5 or 7 or 9 or 10))
                    foreach (var point in Children(data.Bytes, 1))
                        yield return data.Number switch
                        {
                            5 or 7 => new Point(meter, name, Attributes(point, 7), NumberValue(point)),
                            _ => new Point(meter, name, Attributes(point, data.Number == 9 ? 9 : 1), Fixed(point, 4)),
                        };
            }
        }
    }

    internal static IEnumerable<Span> Spans(byte[] request) =>
        Children(request, 1)
            .SelectMany(resource => Children(resource, 2))
            .SelectMany(scope => Children(scope, 2))
            .Select(span => new Span(
                Convert.ToHexStringLower(Children(span, 2).Single()),
                Text(span, 5),
                Fixed(span, 7),
                Fixed(span, 8),
                Attributes(span, 9),
                Children(span, 11).Select(occurrence => Fixed(occurrence, 1)).ToList()));

    internal static IEnumerable<Log> Logs(byte[] request)
    {
        foreach (var scope in Children(request, 1).SelectMany(resource => Children(resource, 2)))
        {
            var category = Children(scope, 1).Select(value => Text(value, 1)).SingleOrDefault() ?? string.Empty;
            foreach (var record in Children(scope, 2))
                yield return new Log(
                    category,
                    Children(record, 5).Select(AnyValue).SingleOrDefault() ?? string.Empty,
                    Attributes(record, 6));
        }
    }

    private static double NumberValue(byte[] point) =>
        Fields(point).Select(field => field.Number switch
        {
            4 => BitConverter.UInt64BitsToDouble(field.Value),
            6 => (double)(long)field.Value,
            _ => double.NaN,
        }).FirstOrDefault(value => !double.IsNaN(value));

    private static Dictionary<string, string> Attributes(byte[] message, int number)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in Children(message, number))
            attributes[Text(pair, 1)] = Children(pair, 2).Select(AnyValue).SingleOrDefault() ?? string.Empty;
        return attributes;
    }

    private static string AnyValue(byte[] value) =>
        Fields(value).Select(field => field.Number switch
        {
            1 => Encoding.UTF8.GetString(field.Bytes),
            4 => BitConverter.UInt64BitsToDouble(field.Value).ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => ((long)field.Value).ToString(System.Globalization.CultureInfo.InvariantCulture),
        }).FirstOrDefault() ?? string.Empty;

    private static IEnumerable<byte[]> Children(byte[] message, int number) =>
        Fields(message).Where(field => field.Number == number).Select(field => field.Bytes);

    private static string Text(byte[] message, int number) =>
        Children(message, number).Select(Encoding.UTF8.GetString).FirstOrDefault() ?? string.Empty;

    private static ulong Fixed(byte[] message, int number) =>
        Fields(message).Where(field => field.Number == number).Select(field => field.Value).FirstOrDefault();

    private static IEnumerable<(int Number, ulong Value, byte[] Bytes)> Fields(byte[] message)
    {
        var position = 0;
        while (position < message.Length)
        {
            var tag = Varint(message, ref position);
            var number = (int)(tag >> 3);
            switch (tag & 7)
            {
                case 0:
                    yield return (number, Varint(message, ref position), []);
                    break;
                case 1:
                    yield return (number, BinaryPrimitives.ReadUInt64LittleEndian(message.AsSpan(position)), []);
                    position += 8;
                    break;
                case 2:
                    var length = (int)Varint(message, ref position);
                    yield return (number, 0, message.AsSpan(position, length).ToArray());
                    position += length;
                    break;
                case 5:
                    yield return (number, BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(position)), []);
                    position += 4;
                    break;
                default:
                    throw new InvalidDataException($"Unexpected protobuf wire type {tag & 7}.");
            }
        }
    }

    private static ulong Varint(byte[] message, ref int position)
    {
        ulong value = 0;
        for (var shift = 0; ; shift += 7)
        {
            var current = message[position++];
            value |= (ulong)(current & 0x7F) << shift;
            if (current < 0x80)
                return value;
        }
    }
}
