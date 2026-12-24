using System.Text.Json.Serialization;
using NestDeck.Models.Settings;

namespace NestDeck.Platform;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(AppearancePreferences))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(bool?))]
internal partial class PlatformJsonContext : JsonSerializerContext
{
}
