using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiOrchestration.Contracts.Api;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(LocalHostEndpointV1))]
public partial class LocalHostEndpointJsonContext : JsonSerializerContext { }
