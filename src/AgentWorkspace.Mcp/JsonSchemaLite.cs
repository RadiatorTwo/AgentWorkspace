using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentWorkspace.Mcp;

/// <summary>Small JSON Schema subset validator for tool inputs: type, required, properties, additionalProperties=false, items, enum, min/max bounds.</summary>
public static class JsonSchemaLite
{
    public static List<string> Validate(JsonNode? schema, JsonElement value, string path = "$")
    {
        var errors = new List<string>();
        Check(schema as JsonObject, value, path, errors);
        return errors;
    }

    private static void Check(JsonObject? schema, JsonElement v, string path, List<string> errors)
    {
        if (schema == null) return;
        var type = schema["type"]?.GetValue<string>();
        if (type != null && !TypeMatches(type, v)) { errors.Add($"{path}: expected {type}, got {Kind(v)}"); return; }
        if (schema["enum"] is JsonArray en && v.ValueKind == JsonValueKind.String && !en.Any(x => x?.GetValue<string>() == v.GetString()))
            errors.Add($"{path}: must be one of [{string.Join(", ", en.Select(x => x?.ToString()))}]");
        switch (v.ValueKind)
        {
            case JsonValueKind.String:
                var len = v.GetString()!.Length;
                if (schema["minLength"] is { } mn && len < Num(mn)) errors.Add($"{path}: must be at least {mn} characters");
                if (schema["maxLength"] is { } mx && len > Num(mx)) errors.Add($"{path}: must be at most {mx} characters");
                break;
            case JsonValueKind.Number:
                var d = v.GetDouble();
                if (schema["minimum"] is { } lo && d < Num(lo)) errors.Add($"{path}: must be >= {lo}");
                if (schema["maximum"] is { } hi && d > Num(hi)) errors.Add($"{path}: must be <= {hi}");
                break;
            case JsonValueKind.Array:
                if (schema["maxItems"] is { } mi && v.GetArrayLength() > Num(mi)) errors.Add($"{path}: at most {mi} items");
                if (schema["minItems"] is { } ni && v.GetArrayLength() < Num(ni)) errors.Add($"{path}: at least {ni} items");
                if (schema["items"] is JsonObject items) { var i = 0; foreach (var e in v.EnumerateArray()) Check(items, e, $"{path}[{i++}]", errors); }
                break;
            case JsonValueKind.Object:
                var props = schema["properties"] as JsonObject;
                if (schema["required"] is JsonArray req)
                    foreach (var r in req) if (!v.TryGetProperty(r!.GetValue<string>(), out var rv) || rv.ValueKind == JsonValueKind.Null) errors.Add($"{path}.{r}: required");
                foreach (var p in v.EnumerateObject())
                {
                    if (props != null && props[p.Name] is JsonObject ps) { if (p.Value.ValueKind != JsonValueKind.Null) Check(ps, p.Value, $"{path}.{p.Name}", errors); }
                    else if (schema["additionalProperties"] is JsonValue ap && ap.TryGetValue<bool>(out var allowed) && !allowed) errors.Add($"{path}.{p.Name}: unknown property");
                }
                break;
        }
    }

    /// <summary>Reads a numeric schema keyword regardless of the CLR type behind the node (int literal, long, double or parsed JSON).</summary>
    private static double Num(JsonNode n) => double.Parse(n.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static bool TypeMatches(string type, JsonElement v) => type switch
    {
        "string" => v.ValueKind == JsonValueKind.String,
        "integer" => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out _),
        "number" => v.ValueKind == JsonValueKind.Number,
        "boolean" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "array" => v.ValueKind == JsonValueKind.Array,
        "object" => v.ValueKind == JsonValueKind.Object,
        _ => true,
    };

    private static string Kind(JsonElement v) => v.ValueKind.ToString().ToLowerInvariant();
}
