using System.Text.Json;
using System.Text.Json.Serialization;

namespace DupLens.Core;

/// <summary>Shared Hash128 ↔ hex-string JSON converter (Reporting + Storage use one source of truth).</summary>
public sealed class Hash128JsonConverter : JsonConverter<Hash128>
{
    public override Hash128 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Hash128.ParseHex(reader.GetString()!);

    public override void Write(Utf8JsonWriter writer, Hash128 value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToHex());
}
