using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Soenneker.Fred.Runners.OpenApiClient.Utils;

internal static partial class GeneratedRoutes
{
    [GeneratedRegex("base\\(requestAdapter, \"\\{\\+baseurl\\}([^\\\"{?]+)([^\\\"]*)\"")]
    private static partial Regex Constructor();

    [GeneratedRegex(@"[a-zA-Z_][a-zA-Z0-9_]*")]
    private static partial Regex QueryName();

    internal static void Verify(string directory, JsonObject paths)
    {
        var missing = paths.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(directory, "*RequestBuilder.cs", SearchOption.AllDirectories))
        {
            string code = File.ReadAllText(file);
            if (!code.Contains("new RequestInformation(Method.GET,", StringComparison.Ordinal))
                continue;
            Match match = Constructor().Match(code);
            string path = match.Groups[1].Value;
            if (!missing.Remove(path))
                throw new InvalidDataException($"Unexpected or duplicate GET builder: {Path.GetFileName(file)}.");

            HashSet<string> names = QueryName().Matches(match.Groups[2].Value).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
            foreach (JsonNode? parameter in paths[path]!["get"]!["parameters"]!.AsArray())
            {
                string name = parameter!["name"]!.GetValue<string>();
                if (!names.Contains(name))
                    throw new InvalidDataException($"Generated GET {path} is missing parameter {name}.");
            }
        }

        if (missing.Count != 0)
            throw new InvalidDataException($"Missing generated routes: {string.Join(", ", missing)}");
    }
}
