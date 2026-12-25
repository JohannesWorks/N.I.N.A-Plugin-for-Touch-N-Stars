using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TouchNStars.Server.V3.Core;

/// <summary>
/// The JSON of the <c>/api/v3</c> contract. Same settings as the ninaAPI (enums by name, null left out, NaN and
/// Infinity as "NaN" and "Infinity"), because device fields keep their values; only times are always UTC.
/// </summary>
internal static class ContractJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter(), new UtcDateTimeConverter() }
    };

    public static string Serialize(object value) => JsonSerializer.Serialize(value, Options);

    public static T Deserialize<T>(ReadOnlySpan<byte> json) => JsonSerializer.Deserialize<T>(json, Options);

    private sealed class UtcDateTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetDateTime().ToUniversalTime();

        // NINA uses DateTime.Now; ToUniversalTime also takes an unspecified kind as local time.
        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToUniversalTime());
    }
}
