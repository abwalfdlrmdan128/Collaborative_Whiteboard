using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncBoard.Core.Protocol;

/// <summary>One shared set of JSON options so the server, the agent and the tests all agree on the wire format.</summary>
public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false
        };
        // Enums travel as names ("DrawLine"), never as numbers.
        o.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
        return o;
    }

    public static byte[] SerializeToUtf8(object? value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);
    public static string Serialize(object? value) => JsonSerializer.Serialize(value, Options);
    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8) => JsonSerializer.Deserialize<T>(utf8, Options);
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
    public static JsonElement ToElement(object value) => JsonSerializer.SerializeToElement(value, Options);
    public static T? FromElement<T>(JsonElement e) => e.Deserialize<T>(Options);
}
