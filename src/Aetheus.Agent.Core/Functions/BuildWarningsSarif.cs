// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// Writes build warnings as a SARIF 2.1.0 log, one run per tool that ran, each result at level <c>warning</c>. The
/// identity of a result is its rule, its file and its text, numbered when the same text comes back in the same file, and
/// never its line: a warning that moves with the code above it stays the same finding, and two of them stay two.
/// </summary>
internal static class BuildWarningsSarif
{
    private static readonly JsonWriterOptions s_writerOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Write(BuildWarningLog log)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, s_writerOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("version", "2.1.0");
            writer.WriteString("$schema", "https://json.schemastore.org/sarif-2.1.0.json");
            writer.WriteStartArray("runs");
            if (log.BuiltWithMsBuild) WriteRun(writer, MsBuildWarningLine.Tool, log.Warnings);
            if (log.RanNpm) WriteRun(writer, NpmWarningLines.Tool, log.Warnings);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    private static void WriteRun(Utf8JsonWriter writer, string tool, IReadOnlyList<BuildWarning> warnings)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("tool");
        writer.WriteStartObject("driver");
        writer.WriteString("name", tool);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteStartArray("results");
        var occurrences = new Dictionary<(string, string?, string), int>();
        foreach (var warning in warnings
                     .Where(warning => warning.Tool == tool)
                     .OrderBy(warning => warning.File, StringComparer.Ordinal)
                     .ThenBy(warning => warning.Line)
                     .ThenBy(warning => warning.Code, StringComparer.Ordinal)
                     .ThenBy(warning => warning.Message, StringComparer.Ordinal))
        {
            var key = (warning.Code, warning.File, warning.Message);
            var number = occurrences[key] = occurrences.GetValueOrDefault(key) + 1;
            WriteResult(writer, warning, number);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteResult(Utf8JsonWriter writer, BuildWarning warning, int number)
    {
        writer.WriteStartObject();
        writer.WriteString("ruleId", warning.Code);
        writer.WriteString("level", "warning");
        writer.WriteStartObject("message");
        writer.WriteString("text", warning.Message.Length > 0 ? warning.Message : warning.Code);
        writer.WriteEndObject();
        writer.WriteStartObject("partialFingerprints");
        writer.WriteString("buildWarning/v1",
            string.Join('|', warning.File, warning.Message, number.ToString(CultureInfo.InvariantCulture)));
        writer.WriteEndObject();
        if (warning.File is not null) WriteLocation(writer, warning.File, warning.Line);
        writer.WriteEndObject();
    }

    private static void WriteLocation(Utf8JsonWriter writer, string file, int? line)
    {
        writer.WriteStartArray("locations");
        writer.WriteStartObject();
        writer.WriteStartObject("physicalLocation");
        writer.WriteStartObject("artifactLocation");
        // The reader of the log unescapes the URI: a '%' of a file name must survive it.
        writer.WriteString("uri", file.Replace("%", "%25", StringComparison.Ordinal));
        writer.WriteEndObject();
        if (line is { } position)
        {
            writer.WriteStartObject("region");
            writer.WriteNumber("startLine", position);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndArray();
    }
}
