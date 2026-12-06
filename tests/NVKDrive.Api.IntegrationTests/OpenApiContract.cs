using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace NVKDrive.Api.IntegrationTests;

internal sealed class OpenApiContract
{
    private readonly YamlMappingNode document;

    internal OpenApiContract()
    {
        using var reader = File.OpenText(Path.Combine(BookingApiFixture.Root, "docs/api/openapi.p4.yaml"));
        var stream = new YamlStream();
        stream.Load(reader);
        document = (YamlMappingNode)stream.Documents.Single().RootNode;
    }

    internal void Validate(string method, string route, int status, string? contentType, JsonElement body)
    {
        Assert.Equal("application/json", contentType);
        var responses = (YamlMappingNode)document["paths"][route][method]["responses"];
        Assert.True(responses.Children.TryGetValue(new YamlScalarNode(status.ToString()), out var response),
            $"Undocumented status {status} for {method} {route}. Body: {body}");
        Validate(Resolve(response!)["content"]["application/json"]["schema"], body);
    }

    private void Validate(YamlNode node, JsonElement value)
    {
        var schema = Resolve(node);
        switch (schema["type"].ToString())
        {
            case "object":
                Assert.Equal(JsonValueKind.Object, value.ValueKind);
                var properties = (YamlMappingNode)schema["properties"];
                if (Optional(schema, "required") is YamlSequenceNode required)
                    foreach (var name in required)
                        Assert.True(value.TryGetProperty(name.ToString(), out _), $"Missing {name} in {value}");
                foreach (var property in value.EnumerateObject())
                {
                    if (Optional(properties, property.Name) is { } definition)
                        Validate(definition, property.Value);
                    else
                        Assert.NotEqual("false", Optional(schema, "additionalProperties")?.ToString());
                }
                break;
            case "string":
                Assert.Equal(JsonValueKind.String, value.ValueKind);
                string text = value.GetString()!;
                if (Optional(schema, "enum") is YamlSequenceNode choices)
                    Assert.Contains(text, choices.Select(choice => choice.ToString()));
                if (Optional(schema, "format")?.ToString() == "uuid")
                    Assert.True(Guid.TryParseExact(text, "D", out _), $"Invalid UUID: {text}");
                break;
            case "integer":
                Assert.Equal(JsonValueKind.Number, value.ValueKind);
                Assert.True(value.TryGetInt32(out int number));
                if (Optional(schema, "minimum") is { } minimum)
                    Assert.True(number >= int.Parse(minimum.ToString()));
                if (Optional(schema, "maximum") is { } maximum)
                    Assert.True(number <= int.Parse(maximum.ToString()));
                break;
            default:
                throw new InvalidOperationException($"Unsupported response schema: {schema["type"]}");
        }
    }

    private YamlMappingNode Resolve(YamlNode node)
    {
        var mapping = (YamlMappingNode)node;
        if (Optional(mapping, "$ref") is not { } reference)
            return mapping;
        string[] path = reference.ToString().Split('/');
        Assert.Equal(new[] { "#", "components" }, path[..2]);
        return (YamlMappingNode)document[path[1]][path[2]][path[3]];
    }

    private static YamlNode? Optional(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;
}
