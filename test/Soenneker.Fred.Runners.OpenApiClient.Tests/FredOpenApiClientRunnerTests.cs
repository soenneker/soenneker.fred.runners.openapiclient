using System;
using Soenneker.AngleSharp.Parser;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Soenneker.Fred.Runners.OpenApiClient.Utils;

namespace Soenneker.Fred.Runners.OpenApiClient.Tests;

public sealed class FredOpenApiClientRunnerTests
{
    [Test]
    public async Task DiscoversUnknownRoutesWithoutDependingOnPageFilenames()
    {
        await using var angleSharpParser = new AngleSharpParser();
        var parser = await angleSharpParser.Get();
        var index = new Uri("https://fred.stlouisfed.org/docs/api/fred/v2/");
        var links = ReferenceSource.Discover(parser, index, """
            <a href="./future.html">fred/v2/new/records</a>
            <a href="errors.html">Errors</a>
            <a href="other.html">fred/older</a>
            """, true);
        await Assert.That(links.Count).IsEqualTo(2);
        await Assert.That(links["/fred/v2/new/records"].AbsoluteUri).IsEqualTo(new Uri(index, "future.html").AbsoluteUri);
        await Assert.That(() => ReferenceSource.Discover(parser, index,
            """<a href="https://invalid.example/page">fred/v2/path</a><a href="errors.html">Errors</a>""", true))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task RepairsEditorialOmissionsWithoutChangingStrings()
    {
        var values = ExampleSchema.Parse("""
            { "items": [
              { "note": "a...b" },
              ...
              { "value": "." },
              ...
            ]
            """);
        await Assert.That(values["items"]![0]!["note"]!.GetValue<string>()).IsEqualTo("a...b");
        await Assert.That(values["items"]![1]!["value"]!.GetValue<string>()).IsEqualTo(".");
        await Assert.That(ExampleSchema.Parse("""{{"id":3}""")["id"]!.GetValue<int>()).IsEqualTo(3);
        await Assert.That(() => ExampleSchema.Parse("""{"partial": [""")).Throws<JsonException>();
    }

    [Test]
    public async Task CombinesEveryPageAndTreatsNumericKeysAsAMap()
    {
        JsonObject schema = ExampleSchema.Infer([
            ExampleSchema.Parse("""{"more":true,"cursor":"a","items":[{"id":1},{"id":2,"name":"sample"}]}"""),
            ExampleSchema.Parse("""{"more":false,"items":[{"value":"."}],"lookup":{"123":{"id":1},"456":{"text":"a"}}}""")
        ]);
        var fields = schema["properties"]!;
        await Assert.That(fields["cursor"]!["type"]!.GetValue<string>()).IsEqualTo("string");
        await Assert.That(fields["items"]!["items"]!["properties"]!.AsObject().Count).IsEqualTo(3);
        await Assert.That(fields["lookup"]!["additionalProperties"]!["properties"]!.AsObject().Count).IsEqualTo(2);
    }

    [Test]
    public async Task KeepsVersionsAndTheirErrorContractsSeparate()
    {
        var pages = new Dictionary<string, string>
        {
            ["v1"] = """<pre>{"error_code":400}</pre><ul><li>400 Invalid request</li></ul>""",
            ["v2"] = """<pre>{"code":401}</pre><ul><li>401 Unauthorized</li></ul>""",
            ["/fred/records"] = """
                <h1>fred/records</h1><h4>Request (HTTPS GET)</h4>
                <pre>https://api.stlouisfed.org/fred/records?api_key=demo&amp;file_type=json</pre>
                <pre><code class="json">{"results":[{"x":1}]}</code></pre>
                <h2>Parameters</h2><h3>api_key</h3><h3>file_type</h3><ul><li>string, optional, default: xml</li></ul>
                """,
            ["/fred/v2/records"] = """
                <h1>fred/v2/records</h1><h4>Initial Request (HTTPS GET)</h4>
                <pre>https://api.stlouisfed.org/fred/v2/records?format=json</pre>
                <pre><code class="json">{"results":[{"x":1}],"cursor":"abc"}</code></pre>
                <pre><code class="json">{"results":[{"y":"last"}]}</code></pre>
                <h2>Parameters</h2><h3>format</h3><ul><li>string, optional, default: json</li></ul>
                <h3>limit</h3><ul><li>integer between 1 and 100, optional, default: 50</li></ul>
                <h2>Variables Returned</h2><h3>results</h3><h4>notes</h4><p>Optional notes.</p><ul><li>string</li></ul>
                """
        };
        await using var angleSharpParser = new AngleSharpParser();
        JsonObject spec = FredSpecification.Create(await angleSharpParser.Get(), pages);
        JsonNode first = spec["paths"]!["/fred/records"]!["get"]!;
        JsonNode second = spec["paths"]!["/fred/v2/records"]!["get"]!;
        await Assert.That(first["security"]![0]!["ApiKey"]).IsNotNull();
        await Assert.That(first["parameters"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That(second["security"]![0]!["Bearer"]).IsNotNull();
        await Assert.That(second["responses"]!["401"]).IsNotNull();
        await Assert.That(second["parameters"]![1]!["schema"]!["maximum"]!.GetValue<int>()).IsEqualTo(100);
        var shape = spec["components"]!["schemas"]!["FredV2RecordsResponse"]!["properties"]!;
        await Assert.That(shape["results"]!["items"]!["properties"]!.AsObject().Count).IsEqualTo(3);
        JsonObject partial = spec.DeepClone().AsObject();
        partial["paths"]!.AsObject().Remove("/fred/v2/records");
        await Assert.That(() => ContractGuard.Validate(partial, spec)).Throws<InvalidDataException>();
    }
}
