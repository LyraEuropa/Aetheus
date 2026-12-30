// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>Reads settings by key and refuses a key given twice, of which the reader would otherwise keep the last one
/// without a word.</summary>
internal sealed class UniqueKeysJsonConverter : JsonConverter<Dictionary<string, JsonElement>>
{
    private static readonly JsonSerializerOptions Strict = new() { AllowDuplicateProperties = false };

    public override Dictionary<string, JsonElement>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(ref reader, Strict);

    public override void Write(Utf8JsonWriter writer, Dictionary<string, JsonElement> value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, Strict);
}
