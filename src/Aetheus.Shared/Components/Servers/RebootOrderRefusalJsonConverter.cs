// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aetheus.Shared.Components.Servers;

/// <summary>
/// Writes <see cref="RebootOrderConfirmationDto.Refusal"/> as its number and reads it as a number or a name. The backend writes
/// its enums as names, and the agents up to 1.7.27 read this answer with options that only know numbers: they could not read
/// it, took it for a missing confirmation and refused every reboot (night of 2026-12-23). Declared on the property, it wins
/// over the converters of the options on both sides.
/// </summary>
public sealed class RebootOrderRefusalJsonConverter : JsonConverter<RebootOrderRefusal>
{
    public override RebootOrderRefusal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
            return (RebootOrderRefusal)number;
        if (reader.TokenType == JsonTokenType.String
            && Enum.TryParse<RebootOrderRefusal>(reader.GetString(), ignoreCase: true, out var named))
            return named;
        throw new JsonException($"A {nameof(RebootOrderRefusal)} is a number or a name.");
    }

    public override void Write(Utf8JsonWriter writer, RebootOrderRefusal value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteNumberValue((int)value);
    }
}
