using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Logging;

namespace Soenneker.Fred.Runners.OpenApiClient.Utils;

internal sealed partial class ReferenceSource(ILogger<ReferenceSource> logger)
{
    private static readonly Uri Root = new("https://fred.stlouisfed.org/docs/api/fred/");
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        DefaultRequestHeaders =
        {
            { "Accept", "text/html" },
            { "User-Agent", "Soenneker.Fred.OpenApiClient/1.0 (+https://github.com/soenneker/soenneker.fred.runners.openapiclient)" }
        },
        Timeout = TimeSpan.FromSeconds(60),
        MaxResponseContentBufferSize = 5 * 1024 * 1024
    };

    [GeneratedRegex(@"^fred/[a-z0-9_-]+(?:/[a-z0-9_-]+)*$")]
    private static partial Regex Route();

    internal static Dictionary<string, Uri> Discover(HtmlParser parser, Uri index, string html, bool v2)
    {
        using var doc = parser.ParseDocument(html);
        var links = new Dictionary<string, Uri>(StringComparer.Ordinal);
        foreach (var anchor in doc.QuerySelectorAll("a[href]"))
        {
            string label = anchor.TextContent.Trim().TrimStart('/');
            bool errors = label.Equals("Errors", StringComparison.OrdinalIgnoreCase);
            if (!errors && (!Route().IsMatch(label) || label.StartsWith("fred/v2/", StringComparison.Ordinal) != v2))
                continue;
            if (!Uri.TryCreate(index, anchor.GetAttribute("href"), out Uri? uri) || !Root.IsBaseOf(uri) || uri.UserInfo.Length != 0)
                throw new InvalidDataException($"Unexpected documentation link for {label}.");

            string key = errors ? (v2 ? "v2" : "v1") : "/" + label;
            if (links.TryGetValue(key, out Uri? existing) && existing != uri)
                throw new InvalidDataException($"Conflicting references for {label}.");
            links[key] = uri;
        }

        if (!links.ContainsKey(v2 ? "v2" : "v1") || links.Count < 2)
            throw new InvalidDataException($"Missing operations or error reference at {index}.");
        return links;
    }

    public async Task<IReadOnlyDictionary<string, string>> Load(HtmlParser parser, CancellationToken token)
    {
        var pages = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        foreach (bool v2 in new[] { false, true })
        {
            var index = new Uri(Root, v2 ? "v2/" : "./");
            Dictionary<string, Uri> links = Discover(parser, index, await Get(index, token), v2);
            logger.LogInformation("Found {Count} operations at {Index}", links.Count - 1, index);
            await Parallel.ForEachAsync(links, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token },
                async (entry, ct) => pages[entry.Key] = await Get(entry.Value, ct));
        }
        return pages;
    }

    private async Task<string> Get(Uri uri, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            TimeSpan delay = TimeSpan.FromSeconds(Math.Pow(2, attempt) + Random.Shared.NextDouble());
            try
            {
                using HttpResponseMessage response = await Client.GetAsync(uri, token);
                if (response.Headers.RetryAfter is { } retry)
                    delay = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow ?? delay;
                response.EnsureSuccessStatusCode();
                string html = await response.Content.ReadAsStringAsync(token);
                if (!html.Contains("<h1", StringComparison.OrdinalIgnoreCase) || !html.Contains("</html>", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Incomplete documentation at {uri}.");
                return html;
            }
            catch (Exception e) when (attempt < 4 && !token.IsCancellationRequested && e is
                (HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }
                or TaskCanceledException or InvalidDataException))
            {
                if (delay > TimeSpan.FromMinutes(2))
                    throw;
                logger.LogWarning(e, "Retrying {Page} after attempt {Attempt}", uri, attempt);
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1), token);
            }
        }
    }
}


