using System.Text.Json.Serialization;

namespace Remote.Services.Ai;

public sealed partial class AiSettingsService
{
    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(MetadataDocument))]
    private partial class AiSettingsJsonContext : JsonSerializerContext
    {
    }
}
