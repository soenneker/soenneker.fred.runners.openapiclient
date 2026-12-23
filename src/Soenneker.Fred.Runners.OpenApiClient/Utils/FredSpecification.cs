using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Soenneker.Fred.Runners.OpenApiClient.Utils;

internal static partial class FredSpecification
{
    [GeneratedRegex(@"^([45]\d\d)\s+(.+)")]
    private static partial Regex ErrorCode();

    internal static JsonObject Create(IReadOnlyDictionary<string, string> pages)
    {
        var spec = JsonNode.Parse("""
        {
          "openapi":"3.0.3",
          "info":{"title":"FRED","version":"1.0.0"},
          "servers":[{"url":"https://api.stlouisfed.org"}],
          "paths":{},
          "components":{
            "securitySchemes":{
              "ApiKey":{"type":"apiKey","in":"query","name":"api_key"},
              "Bearer":{"type":"http","scheme":"bearer"}
            },
            "schemas":{}
          }
        }
        """)!.AsObject();
        JsonObject paths = spec["paths"]!.AsObject();
        JsonObject schemas = spec["components"]!["schemas"]!.AsObject();
        var parser = new HtmlParser();
        foreach (string version in new[] { "v1", "v2" })
        {
            bool v2 = version == "v2";
            using IDocument errors = parser.ParseDocument(pages[version]);
            var responses = ErrorResponses(errors, v2 ? "V2Error" : "V1Error", schemas);
            int count = 0;
            foreach ((string path, string html) in pages.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                if (!path.StartsWith("/fred/", StringComparison.Ordinal) || path.StartsWith("/fred/v2/", StringComparison.Ordinal) != v2)
                    continue;
                try
                {
                    using IDocument doc = parser.ParseDocument(html);
                    paths.Add(path, new JsonObject { ["get"] = Operation(doc, path, v2, responses, schemas) });
                    count++;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    throw new InvalidDataException($"Failed to parse {path}: {e.Message}", e);
                }
            }
            if (count == 0)
                throw new InvalidDataException($"No operations for {version}.");
        }
        return spec;
    }

    private static JsonObject Operation(IDocument doc, string path, bool v2, JsonObject errors, JsonObject schemas)
    {
        if (doc.QuerySelector("h1") is not { } title || "/" + DocumentationFields.Text(title).TrimStart('/') != path)
            throw new InvalidDataException("The linked reference does not match its advertised path.");

        string[] requests = doc.QuerySelectorAll("pre").Select(p => p.TextContent.Trim())
            .Where(t => t.StartsWith("https://api.stlouisfed.org" + path + "?", StringComparison.Ordinal)).ToArray();
        if (requests.Length == 0 || !doc.QuerySelectorAll("h4").Any(h => DocumentationFields.Text(h).Contains("HTTPS GET", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Missing GET request examples.");
        var keys = requests.SelectMany(r => new Uri(r).Query.TrimStart('?').Split('&')).Select(p => p.Split('=')[0]).ToHashSet(StringComparer.Ordinal);
        if (keys.Contains("api_key") == v2)
            throw new InvalidDataException("Unexpected authentication in request example.");

        JsonArray parameters = DocumentationFields.Parameters(doc, v2, keys);
        var examples = doc.QuerySelectorAll("pre code.json, pre code.language-json, pre.json")
            .Select(e => ExampleSchema.Parse(e.TextContent)).ToArray();
        JsonObject schema = ExampleSchema.Infer(examples);
        if (schema["properties"] is not JsonObject { Count: > 0 })
            throw new InvalidDataException("Missing structured JSON response.");
        DocumentationFields.EnrichResponse(doc, schema);

        string id = string.Concat(path.Split(new[] { '/', '_', '-' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => char.ToUpperInvariant(x[0]) + x[1..]));
        string model = id + "Response";
        schemas.Add(model, schema);
        var responses = errors.DeepClone().AsObject();
        responses["200"] = Response("Success", model);
        string description = doc.QuerySelectorAll("h2").FirstOrDefault(h => DocumentationFields.Text(h) == "Description")
            ?.NextElementSibling?.TextContent.Trim() ?? path;

        return new JsonObject
        {
            ["operationId"] = id, ["description"] = description,
            ["security"] = new JsonArray(new JsonObject { [v2 ? "Bearer" : "ApiKey"] = new JsonArray() }),
            ["parameters"] = parameters, ["responses"] = responses
        };
    }

    private static JsonObject ErrorResponses(IDocument doc, string model, JsonObject schemas)
    {
        string example = doc.QuerySelectorAll("pre").Select(p => p.TextContent.Trim())
            .First(t => t.Contains('{') && t.EndsWith('}'));
        schemas.Add(model, ExampleSchema.Infer([ExampleSchema.Parse(example[example.IndexOf('{')..])]));
        var result = new JsonObject();
        foreach (IElement li in doc.QuerySelectorAll("li"))
            if (ErrorCode().Match(DocumentationFields.Text(li)) is { Success: true } match)
                result[match.Groups[1].Value] = Response(match.Groups[2].Value, model);
        if (result.Count == 0)
            throw new InvalidDataException("No documented HTTP errors.");
        return result;
    }

    private static JsonObject Response(string description, string model) => new()
    {
        ["description"] = description,
        ["content"] = new JsonObject
        {
            ["application/json"] = new JsonObject { ["schema"] = new JsonObject { ["$ref"] = "#/components/schemas/" + model } }
        }
    };
}
