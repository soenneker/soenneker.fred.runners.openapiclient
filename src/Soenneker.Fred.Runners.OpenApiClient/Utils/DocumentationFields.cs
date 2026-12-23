using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace Soenneker.Fred.Runners.OpenApiClient.Utils;

internal static partial class DocumentationFields
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^[a-z][a-z0-9_]*$")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"(?i)\binteger between (\d+) and (\d+)")]
    private static partial Regex Range();

    [GeneratedRegex(@"(?i)\bdefault:\s*([a-z0-9_-]+)(?:\s*\([^)]*\))?\.?$")]
    private static partial Regex DefaultValue();

    [GeneratedRegex(@"(?i)\b(?:one|on) of the following (?:strings|values):\s*((?:'[^']+'(?:,\s*)?)+)")]
    private static partial Regex Choices();

    [GeneratedRegex(@"'([^']+)'")]
    private static partial Regex Choice();

    internal static string Text(IElement element) => Spaces().Replace(element.TextContent, " ").Trim();

    private static IEnumerable<(string Name, string Description, string[] Rules)> Fields(IElement[] nodes, string heading)
    {
        for (int i = 0; i < nodes.Length; i++)
        {
            if (nodes[i].LocalName != heading)
                continue;
            string name = Text(nodes[i]);
            if (!Identifier().IsMatch(name))
                throw new InvalidDataException($"Invalid field heading: {name}");
            int end = i + 1;
            while (end < nodes.Length && nodes[end].LocalName is not ("h2" or "h3" or "h4"))
                end++;
            var section = nodes[(i + 1)..end];
            string description = section.FirstOrDefault(e => e.LocalName == "p") is { } p ? Text(p) : "";
            string[] rules = section.Where(e => e.LocalName == "li").Select(Text).ToArray();
            yield return (name, description, rules);
        }
    }

    internal static JsonArray Parameters(IDocument doc, bool v2, HashSet<string> exampleKeys)
    {
        var nodes = Section(doc, "Parameters");
        var parameters = new JsonArray();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string name, string description, string[] rules) in Fields(nodes, "h3"))
        {
            if (!names.Add(name))
                throw new InvalidDataException($"Duplicate parameter: {name}");
            if (name == "api_key")
                continue;
            string first = rules.FirstOrDefault() ?? "";
            bool required = rules.Any(r => r.StartsWith("required", StringComparison.OrdinalIgnoreCase) ||
                r.Contains(", required", StringComparison.OrdinalIgnoreCase)) || (rules.Length == 0 && exampleKeys.Contains(name));
            bool integer = first.StartsWith("integer", StringComparison.OrdinalIgnoreCase) ||
                           first.StartsWith("non-negative integer", StringComparison.OrdinalIgnoreCase);
            var schema = new JsonObject { ["type"] = integer ? "integer" : "string" };
            if (Range().Match(first) is { Success: true } bounds)
            {
                schema["minimum"] = int.Parse(bounds.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                schema["maximum"] = int.Parse(bounds.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            }
            if (first.StartsWith("non-negative", StringComparison.OrdinalIgnoreCase))
                schema["minimum"] = 0;

            foreach (string rule in rules)
            {
                if (DefaultValue().Match(rule) is { Success: true } match)
                {
                    string value = match.Groups[1].Value;
                    if (integer && int.TryParse(value, out int count))
                        schema["default"] = count;
                    else if (!integer)
                        schema["default"] = value;
                }
                if (Choices().Match(rule) is { Success: true } options)
                {
                    var choices = new JsonArray();
                    foreach (Match item in Choice().Matches(options.Groups[1].Value))
                    {
                        string value = item.Groups[1].Value;
                        if (integer && int.TryParse(value, out int number))
                            choices.Add((JsonNode)number);
                        else if (!integer)
                            choices.Add((JsonNode)value);
                    }
                    if (choices.Count > 0)
                        schema["enum"] = choices;
                }
            }

            if (name == (v2 ? "format" : "file_type"))
                schema["default"] = "json";
            parameters.Add((JsonNode)new JsonObject
            {
                ["name"] = name, ["in"] = "query", ["description"] = description,
                ["required"] = required, ["schema"] = schema
            });
        }
        if (names.Contains("api_key") == v2 || !names.Contains(v2 ? "format" : "file_type"))
            throw new InvalidDataException("The documented authentication or response format has changed.");
        return parameters;
    }

    private static IElement[] Section(IDocument doc, string name) => (doc.QuerySelector("#content-container") ?? doc.Body!).QuerySelectorAll("h2,h3,h4,p,li")
        .SkipWhile(e => e.LocalName != "h2" || !Text(e).StartsWith(name, StringComparison.OrdinalIgnoreCase))
        .Skip(1).TakeWhile(e => e.LocalName != "h2").ToArray();

    // The v2 reference flattens nested sections. Match them to the response tree by field name.
    internal static void EnrichResponse(IDocument doc, JsonObject response)
    {
        IElement[] nodes = Section(doc, "Variables Returned");
        foreach (var field in Fields(nodes, "h3"))
        {
            JsonObject? schema = Find(response, field.Name);
            if (schema == null)
                throw new InvalidDataException($"Unable to locate documented response field {field.Name} in any example.");
            if (field.Description.Length > 0)
                schema["description"] = field.Description;
            JsonObject target = (schema["items"] ?? schema).AsObject();
            int start = Array.FindIndex(nodes, e => e.LocalName == "h3" && Text(e) == field.Name);
            var children = nodes.Skip(start + 1).TakeWhile(e => e.LocalName != "h3").ToArray();
            foreach (var child in Fields(children, "h4"))
            {
                target["properties"] ??= new JsonObject();
                JsonObject properties = target["properties"]!.AsObject();
                string rule = child.Rules.FirstOrDefault() ?? "";
                properties[child.Name] ??= new JsonObject { ["type"] = rule.StartsWith("integer", StringComparison.OrdinalIgnoreCase) ? "integer" : "string" };
                properties[child.Name]!["description"] = child.Description;
            }
        }
    }

    private static JsonObject? Find(JsonObject schema, string name)
    {
        if (schema["items"] is JsonObject item)
            return Find(item, name);
        if (schema["properties"] is not JsonObject properties)
            return null;
        if (properties[name] is JsonObject match)
            return match;
        foreach (JsonNode? child in properties.Select(p => p.Value))
            if (child is JsonObject obj && Find(obj, name) is { } found)
                return found;
        return null;
    }
}


