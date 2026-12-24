using System.Text.Json.Serialization;
using NestDeck.Core.Hosts;

namespace NestDeck.Data.Hosts;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(SshOptions))]
[JsonSerializable(typeof(RdpOptions))]
[JsonSerializable(typeof(TelnetOptions))]
[JsonSerializable(typeof(SerialOptions))]
[JsonSerializable(typeof(VncOptions))]
internal partial class HostJsonContext : JsonSerializerContext
{
}
