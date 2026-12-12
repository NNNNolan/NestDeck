using System.Text.Json.Serialization;
using Remote.UI.Models.Settings;

namespace Remote.UI.Platform;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(AppearancePreferences))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(bool?))]
internal partial class PlatformJsonContext : JsonSerializerContext
{
}
