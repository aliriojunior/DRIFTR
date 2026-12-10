using System.Text.Json;
using System.Text.Json.Serialization;
using PokeQuad.Resources.Policy;

namespace PokeQuad.Presentation;

/// <summary>Damage to resource preferences falls back independently of language, sidebar and other UI settings.</summary>
internal sealed class ResourceControlSettingsConverter : JsonConverter<ResourceControlPreferences>
{
    public override ResourceControlPreferences Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(nameof(ResourceControlPreferences.Version), out JsonElement version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int schema) ||
            schema != ResourceControlPreferences.CurrentVersion ||
            !root.TryGetProperty(nameof(ResourceControlPreferences.Mode), out _) ||
            !root.TryGetProperty(nameof(ResourceControlPreferences.Budget), out _))
            return ResourceControlPreferences.Default;
        try
        {
            ResourceControlPreferences? value = root.Deserialize<ResourceControlPreferences>(options);
            return value is { IsValid: true } ? value : ResourceControlPreferences.Default;
        }
        catch (JsonException)
        {
            return ResourceControlPreferences.Default;
        }
    }

    public override void Write(Utf8JsonWriter writer, ResourceControlPreferences value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}
