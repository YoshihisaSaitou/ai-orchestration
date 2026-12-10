using System.Text.Json;
using AiOrchestration.Application.Ports;

namespace AiOrchestration.Infrastructure.Models;

internal static class ManagedRoleSchemas
{
    private static readonly JsonElement Schemas = LoadSchemas();

    public static object ResponseFormat(RoleOutputFormat format)
    {
        var name = format.ToString();
        return new { type = "json_schema", json_schema = new { name, strict = true, schema = Schemas.GetProperty(name) } };
    }

    private static JsonElement LoadSchemas()
    {
        using var stream = typeof(ManagedRoleSchemas).Assembly.GetManifestResourceStream(
            typeof(ManagedRoleSchemas), "RoleOutputSchemas.json")
            ?? throw new InvalidOperationException("Managed role schemas are missing.");
        return JsonSerializer.Deserialize<JsonElement>(stream);
    }
}
