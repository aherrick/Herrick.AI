using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Json.Schema;

namespace Herrick.AI;

internal sealed class TypedSchema
{
    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };

    readonly JsonSchema contract;
    public string Json { get; }

    public TypedSchema(Type type)
    {
        Json = Options.GetJsonSchemaAsNode(type, new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (_, node) =>
            {
                if (node is JsonObject obj && obj["properties"] is JsonObject properties)
                {
                    obj["additionalProperties"] = false;
                    obj["required"] = new JsonArray(properties.Select(p => (JsonNode?)JsonValue.Create(p.Key)).ToArray());
                }
                return node;
            }
        }).ToJsonString();
        contract = JsonSchema.FromText(Json);
    }

    public T Read<T>(string json)
    {
        // Validate the same strict contract supplied to providers.
        if (!contract.Evaluate(JsonNode.Parse(json)).IsValid) throw new Miss("schema mismatch");
        return JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("Response was null.");
    }
}
