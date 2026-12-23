using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Soenneker.Fred.Runners.OpenApiClient.Utils;

internal static partial class ExampleSchema
{
    [GeneratedRegex(@"(?m)^[ \t]*(?:\.{3}|…)[, \t]*\r?$")]
    private static partial Regex OmittedRows();

    [GeneratedRegex(@"^\{\s*\{")]
    private static partial Regex DuplicateOpeningBrace();

    internal static JsonNode Parse(string example)
    {
        // Remove editorial omission markers only on their own line. Literal dots inside strings are data.
        string text = OmittedRows().Replace(example.Trim(), "");
        text = DuplicateOpeningBrace().Replace(text, "{");
        var options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        try
        {
            return JsonNode.Parse(text, documentOptions: options) ?? throw new InvalidDataException("Empty response example.");
        }
        catch (JsonException) when (text.StartsWith('{') && text.TrimEnd().EndsWith(']'))
        {
            // Some pages end after the final array and omit the envelope's closing brace.
            return JsonNode.Parse(text.TrimEnd() + "}", documentOptions: options)!;
        }
    }

    internal static JsonObject Infer(IEnumerable<JsonNode?> values)
    {
        JsonNode[] samples = values.OfType<JsonNode>().ToArray();
        if (samples.Length == 0)
            return new JsonObject();

        string[] kinds = samples.Select(Kind).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (kinds.Length > 1)
        {
            if (kinds.All(k => k is "number" or "integer"))
                return new JsonObject { ["type"] = "number" };
            return new JsonObject { ["oneOf"] = new JsonArray(kinds.Select(k => Infer(samples.Where(x => Kind(x) == k))).ToArray()) };
        }

        string type = kinds[0];
        var schema = new JsonObject { ["type"] = type };
        if (type == "array")
            schema["items"] = Infer(samples.SelectMany(n => n.AsArray()));
        else if (type == "object")
        {
            // Numeric keys represent a map keyed by ID, not properties named after sample records.
            var fields = samples.SelectMany(n => n.AsObject()).GroupBy(p => p.Key, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal);
            var properties = new JsonObject();
            var dynamicValues = new List<JsonNode?>();
            foreach (var field in fields)
            {
                if (field.Key.All(char.IsAsciiDigit))
                    dynamicValues.AddRange(field.Select(p => p.Value));
                else
                    properties[field.Key] = Infer(field.Select(p => p.Value));
            }
            if (properties.Count != 0)
                schema["properties"] = properties;
            if (dynamicValues.Count != 0)
                schema["additionalProperties"] = Infer(dynamicValues);
        }
        else if (type == "integer")
            schema["format"] = "int64";
        return schema;
    }

    private static string Kind(JsonNode node) => node.GetValueKind() switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.Number => node.AsValue().TryGetValue<long>(out _) ? "integer" : "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        _ => throw new InvalidDataException("Unknown JSON value.")
    };
}
