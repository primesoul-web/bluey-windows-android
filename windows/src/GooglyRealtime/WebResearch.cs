using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace GooglyRealtime;

/// <summary>One cited web source returned by Gemini Google Search grounding or open web search.</summary>
public sealed record ResearchSource(string Title, string Url);

/// <summary>One snippet returned by the PC-side open web search fallback.</summary>
public sealed record WebSearchHit(string Title, string Url, string Snippet, string Kind);

/// <summary>A short researched answer: a title, up to four paragraphs, and up to five sources.
/// Port of <c>Mac/WebResearch.swift</c> <c>ResearchReport</c>.</summary>
public sealed record ResearchReport(
    string Question,
    string Title,
    IReadOnlyList<string> Paragraphs,
    IReadOnlyList<ResearchSource> Sources,
    string Model = "",
    string Grounding = "")
{
    /// <summary>Plain text handed to the Live session and saved in the phone transcript.</summary>
    public string PlainText =>
        Paragraphs.Count == 0
            ? Title
            : string.Join("\n\n", new[] { Title }.Concat(Paragraphs));

    /// <summary>Compact single-string preview shown when the report card is collapsed.</summary>
    public string PreviewText =>
        Paragraphs.Count == 0 ? Title : string.Join(" ", Paragraphs);
}

/// <summary>Carries the user-facing error message from web research.</summary>
public sealed class ResearchException(string message) : Exception(message);

/// <summary>
/// Looks things up on the web via the Gemini API's <c>google_search</c> grounding tool
/// (one API key per D11 / plan.md §5 Q1). Port of <c>Mac/WebResearch.swift</c>.
/// </summary>
public sealed partial class WebResearchClient
{
    // gemini-3.5-flash-lite provides 500 RPD on Free Tier text generation and supports Paid Tier
    // native Google Search grounding. Older gemini-2.5-flash-lite returns 404 for new keys, and
    // Gemini 3+/4 native google_search returns 429 when Search grounding is disabled (0/0) on Free Tier,
    // so ResearchAsync automatically falls back to open web search + Gemini synthesis.
    public const string DefaultModel = "gemini-3.5-flash-lite";
    public const int MaxParagraphs = 4;
    public const int MaxSources = 5;
    private const int MaxSynthesisHits = 10;
    private const string SearchUserAgent = "BlueyWindows/0.4.14 (https://github.com/primesoul-web/bluey-windows-android)";
    private static readonly TimeSpan NonDefaultAttemptTimeout = TimeSpan.FromSeconds(25);

    public const string Instructions =
        "Research the question on the web and write a short, friendly report for a busy person. " +
        "First line: a plain title of under eight words. Then one to four short paragraphs (four at most), " +
        "leading with the direct answer, then the most useful details. Plain text only: no markdown, " +
        "no headings, no bullet lists, and no links or citations in the text.";

    public const string FallbackSynthesisInstructions =
        Instructions + " Base your answer ONLY on the web search snippets and today's date in the prompt; " +
        "ignore off-topic search hits. End with a final line in this exact format: " +
        "USED_SOURCES: 1, 3 (comma-separated 1-based numbers of only the hits you relied on, at most 5).";

    private readonly HttpClient _client;
    private readonly string _model;

    public TimeSpan Timeout { get; }

    /// <summary>Optional diagnostics sink reporting active model, fallback path, and latency.</summary>
    public Action<string>? Log { get; set; }

    public WebResearchClient(
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null,
        string? model = null)
    {
        _client = handler is null
            ? new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
            : new HttpClient(handler);
        Timeout = timeout ?? TimeSpan.FromSeconds(90);
        _client.Timeout = Timeout;
        _model = ResolveModel(model);
    }

    public static class ResearchError
    {
        public const string NoKey =
            "I need a Gemini API key for research. Add one under Gemini API Key & Models in the tray menu.";

        public const string TimeoutExceeded =
            "The research didn't come back: this PC couldn't reach Google in 90 seconds — check the internet connection.";

        public static string Failed(string why) =>
            "The research didn't come back: " + Truncate(why, 240);

        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) ? "unknown error" : (s.Length <= max ? s : s[..max]);
    }

    public string Endpoint => EndpointFor(_model);

    public static string ResolveModel(string? model) =>
        string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();

    public static string EndpointFor(string? model) =>
        $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(ResolveModel(model))}:generateContent";

    public static bool SupportsThinkingLevel(string? model)
    {
        var name = ResolveModel(model);
        return name.StartsWith("gemini-3", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("gemini-4", StringComparison.OrdinalIgnoreCase);
    }

    public static JsonObject BuildRequestBody(string question, string? context, string? model = null)
    {
        var prompt = question.Trim();
        if (!string.IsNullOrWhiteSpace(context))
            prompt += $"\n\nWhat's on the user's screen, for context: {context.Trim()}";

        var body = CreateBaseRequestBody(Instructions, prompt, model);
        body["tools"] = new JsonArray
        {
            new JsonObject { ["google_search"] = new JsonObject() },
        };
        return body;
    }

    /// <summary>Builds a plain <c>generateContent</c> request summarizing retrieved web search hits.</summary>
    public static JsonObject BuildSynthesisRequestBody(
        string question,
        string? context,
        IReadOnlyList<WebSearchHit> hits,
        string? model = null,
        DateOnly? today = null)
    {
        var sb = new StringBuilder();
        sb.Append("Question: ").AppendLine(question.Trim());
        sb.Append("Today's date (UTC): ").AppendLine((today ?? DateOnly.FromDateTime(DateTime.UtcNow)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(context))
            sb.Append("What's on the user's screen, for context: ").AppendLine(context.Trim());

        sb.AppendLine().AppendLine("Web search results:");
        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            sb.Append('[').Append(i + 1).Append("] ")
              .Append(hit.Title)
              .Append(" (").Append(hit.Kind).Append(") — ")
              .AppendLine(hit.Url);
            if (!string.IsNullOrWhiteSpace(hit.Snippet))
                sb.Append("    ").AppendLine(hit.Snippet);
        }

        return CreateBaseRequestBody(FallbackSynthesisInstructions, sb.ToString(), model);
    }

    private static JsonObject CreateBaseRequestBody(string instructions, string prompt, string? model)
    {
        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = instructions },
                },
            },
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = prompt },
                    },
                },
            },
        };

        if (SupportsThinkingLevel(model))
        {
            body["generationConfig"] = new JsonObject
            {
                ["thinkingConfig"] = new JsonObject
                {
                    ["thinkingLevel"] = "LOW",
                },
            };
        }

        return body;
    }

    /// <summary>Runs research via Gemini <c>google_search</c>, falling back to open web search + Gemini synthesis on Free Tier.</summary>
    public async Task<ResearchReport> ResearchAsync(
        string? apiKey,
        string question,
        string? context = null,
        string? model = null,
        CancellationToken ct = default)
    {
        var trimmed = question?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
            throw new ResearchException(ResearchError.Failed("empty question"));
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ResearchException(ResearchError.NoKey);

        var key = apiKey.Trim();
        var activeModel = string.IsNullOrWhiteSpace(model) ? _model : model.Trim();
        var body = BuildRequestBody(trimmed, context, activeModel);

        Log?.Invoke($"web_research trying native google_search (model {activeModel})");
        var primary = await PostGeminiAsync(key, activeModel, body, NonDefaultAttemptTimeout, ct).ConfigureAwait(false);
        if (!primary.TimedOut && (int)primary.Status is >= 200 and < 300)
        {
            Log?.Invoke($"web_research native ok (model {activeModel}, {primary.ElapsedMs} ms)");
            return ParseResponse(trimmed, primary.Payload) with
            {
                Model = activeModel,
                Grounding = "native google_search",
            };
        }

        if (primary.TimedOut)
        {
            Log?.Invoke($"web_research native timed out (model {activeModel}, {primary.ElapsedMs} ms); checking open web search");
        }
        else
        {
            var explained = FormatGeminiFailure(primary.Status, primary.Payload, activeModel);
            Log?.Invoke($"web_research native -> HTTP {(int)primary.Status} (model {activeModel}, {primary.ElapsedMs} ms)");
            if (!ShouldFallbackToOpenWebSearch(primary.Status, primary.Payload))
                throw new ResearchException(ResearchError.Failed(explained));
        }

        var hits = await SearchWebAsync(trimmed, ct).ConfigureAwait(false);
        Log?.Invoke($"web_research open web search returned {hits.Count} hits");
        if (hits.Count == 0)
        {
            if (primary.TimedOut)
                throw new ResearchException(ResearchError.TimeoutExceeded);
            throw new ResearchException(ResearchError.Failed(FormatGeminiFailure(primary.Status, primary.Payload, activeModel)));
        }

        var synthesisModel = (primary.TimedOut || primary.Status == HttpStatusCode.NotFound) ? DefaultModel : activeModel;
        var synthBody = BuildSynthesisRequestBody(trimmed, context, hits, synthesisModel);
        var synthTimeout = synthesisModel.Equals(DefaultModel, StringComparison.OrdinalIgnoreCase) ? Timeout : NonDefaultAttemptTimeout;
        var synth = await PostGeminiAsync(key, synthesisModel, synthBody, synthTimeout, ct).ConfigureAwait(false);

        if ((synth.TimedOut
             || ((int)synth.Status is < 200 or >= 300
                 && (synth.Status == HttpStatusCode.NotFound || synth.Status == HttpStatusCode.TooManyRequests)))
            && !synthesisModel.Equals(DefaultModel, StringComparison.OrdinalIgnoreCase))
        {
            var why = synth.TimedOut ? $"timed out after {synth.ElapsedMs} ms" : $"HTTP {(int)synth.Status}";
            Log?.Invoke($"web_research synthesis {why} (model {synthesisModel}); retrying with {DefaultModel}");
            synthesisModel = DefaultModel;
            synthBody = BuildSynthesisRequestBody(trimmed, context, hits, synthesisModel);
            synth = await PostGeminiAsync(key, synthesisModel, synthBody, Timeout, ct).ConfigureAwait(false);
        }

        if (synth.TimedOut)
            throw new ResearchException(ResearchError.TimeoutExceeded);
        if ((int)synth.Status is < 200 or >= 300)
            throw new ResearchException(ResearchError.Failed(FormatGeminiFailure(synth.Status, synth.Payload, synthesisModel)));

        Log?.Invoke($"web_research synthesis ok (model {synthesisModel}, grounding open_web_search, {synth.ElapsedMs} ms)");
        return ParseSynthesisResponse(trimmed, synth.Payload, hits) with
        {
            Model = synthesisModel,
            Grounding = "open web search",
        };
    }

    private readonly record struct GeminiCallResult(bool TimedOut, HttpStatusCode Status, string Payload, long ElapsedMs);

    private async Task<GeminiCallResult> PostGeminiAsync(
        string apiKey,
        string model,
        JsonObject body,
        TimeSpan attemptLimit,
        CancellationToken ct)
    {
        var effectiveLimit = attemptLimit < Timeout ? attemptLimit : Timeout;
        using var request = new HttpRequestMessage(HttpMethod.Post, EndpointFor(model));
        request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        var sw = Stopwatch.StartNew();
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attemptCts.CancelAfter(effectiveLimit);

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, attemptCts.Token).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(attemptCts.Token).ConfigureAwait(false);
            using (response)
                return new GeminiCallResult(false, response.StatusCode, payload, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new GeminiCallResult(true, 0, "", sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException e)
        {
            throw new ResearchException(ResearchError.Failed(e.Message));
        }
    }

    internal static bool ShouldFallbackToOpenWebSearch(HttpStatusCode status, string payload)
    {
        if (payload.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase)
            || payload.Contains("API key not valid", StringComparison.OrdinalIgnoreCase))
            return false;

        return status switch
        {
            HttpStatusCode.NotFound => true,
            HttpStatusCode.TooManyRequests => true,
            HttpStatusCode.Forbidden or HttpStatusCode.BadRequest =>
                payload.Contains("google_search", StringComparison.OrdinalIgnoreCase)
                || payload.Contains("grounding", StringComparison.OrdinalIgnoreCase)
                || payload.Contains("quota", StringComparison.OrdinalIgnoreCase)
                || payload.Contains("not supported", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static string FormatGeminiFailure(HttpStatusCode status, string payload, string model)
    {
        var explained = RealtimeMinter.Explain((int)status, payload);
        if ((int)status == 429 && !model.Equals(DefaultModel, StringComparison.OrdinalIgnoreCase))
            explained += $" Tip: switch Research model to {DefaultModel} (500/day Free Tier) in Gemini API Key & Models…";
        return explained;
    }

    /// <summary>Queries un-gated public RSS/JSON search APIs when Gemini native search is unavailable on Free Tier.</summary>
    internal async Task<IReadOnlyList<WebSearchHit>> SearchWebAsync(string query, CancellationToken ct)
    {
        var feedTimeout = Timeout < TimeSpan.FromSeconds(12) ? Timeout : TimeSpan.FromSeconds(12);
        using var feedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        feedCts.CancelAfter(feedTimeout);

        var wikiTask = FetchWikipediaHitsAsync(query, feedCts.Token);
        var newsTask = FetchGoogleNewsHitsAsync(query, feedCts.Token);
        var bingTask = FetchBingRssHitsAsync(query, feedCts.Token);
        var ddgTask = FetchDuckDuckGoHitsAsync(query, feedCts.Token);

        await Task.WhenAll(wikiTask, newsTask, bingTask, ddgTask).ConfigureAwait(false);

        return InterleaveAndDedupeHits(
            [wikiTask.Result, newsTask.Result, bingTask.Result, ddgTask.Result],
            MaxSynthesisHits);
    }

    internal static IReadOnlyList<WebSearchHit> InterleaveAndDedupeHits(
        IReadOnlyList<IReadOnlyList<WebSearchHit>> buckets,
        int limit)
    {
        var combined = new List<WebSearchHit>(limit);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var maxDepth = buckets.Count == 0 ? 0 : buckets.Max(b => b.Count);
        for (var i = 0; i < maxDepth && combined.Count < limit; i++)
        {
            foreach (var bucket in buckets)
            {
                if (i >= bucket.Count) continue;
                var hit = bucket[i];
                var cleaned = CleanUrl(hit.Url);
                if (!IsSafeWebUrl(cleaned) || !seen.Add(cleaned)) continue;

                var title = string.IsNullOrWhiteSpace(hit.Title) ? HostTitle(cleaned) : hit.Title.Trim();
                combined.Add(hit with { Title = title, Url = cleaned });
                if (combined.Count >= limit) break;
            }
        }

        return combined;
    }

    private async Task<string?> TryFetchStringAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", SearchUserAgent);
        request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        try
        {
            using var response = await _client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (TaskCanceledException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<WebSearchHit>> FetchWikipediaHitsAsync(string query, CancellationToken ct)
    {
        var url =
            $"https://en.wikipedia.org/w/api.php?action=query&generator=search&gsrsearch={Uri.EscapeDataString(query)}" +
            "&gsrlimit=4&prop=extracts|info&inprop=url&exintro=1&explaintext=1&exchars=1200&format=json&utf8=1";
        var json = await TryFetchStringAsync(url, ct).ConfigureAwait(false);
        return json is null ? [] : ParseWikipediaHits(json);
    }

    private async Task<IReadOnlyList<WebSearchHit>> FetchGoogleNewsHitsAsync(string query, CancellationToken ct)
    {
        var url =
            $"https://news.google.com/rss/search?q={Uri.EscapeDataString(query)}&hl=en-US&gl=US&ceid=US:en";
        var xml = await TryFetchStringAsync(url, ct).ConfigureAwait(false);
        return xml is null ? [] : ParseRssHits(xml, "news", 4);
    }

    private async Task<IReadOnlyList<WebSearchHit>> FetchBingRssHitsAsync(string query, CancellationToken ct)
    {
        var url =
            $"https://www.bing.com/search?format=rss&q={Uri.EscapeDataString(query)}&setlang=en-US&cc=US&count=6";
        var xml = await TryFetchStringAsync(url, ct).ConfigureAwait(false);
        return xml is null ? [] : ParseRssHits(xml, "web", 4);
    }

    private async Task<IReadOnlyList<WebSearchHit>> FetchDuckDuckGoHitsAsync(string query, CancellationToken ct)
    {
        var url =
            $"https://api.duckduckgo.com/?q={Uri.EscapeDataString(query)}&format=json&no_html=1&skip_disambig=1";
        var json = await TryFetchStringAsync(url, ct).ConfigureAwait(false);
        return json is null ? [] : ParseDuckDuckGoHits(json);
    }

    internal static IReadOnlyList<WebSearchHit> ParseWikipediaHits(string json)
    {
        try
        {
            if (JsonNode.Parse(json)?["query"]?["pages"] is not JsonObject pages)
                return [];

            var ordered = new List<(int Index, WebSearchHit Hit)>();
            foreach (var entry in pages)
            {
                if (entry.Value is not JsonObject page) continue;
                var link = page["fullurl"]?.GetValue<string>();
                var title = page["title"]?.GetValue<string>()?.Trim();
                var extract = CollapseWhitespace(page["extract"]?.GetValue<string>() ?? "");
                if (!IsSafeWebUrl(link) || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(extract))
                    continue;

                var idx = page["index"]?.GetValue<int>() ?? int.MaxValue;
                ordered.Add((idx, new WebSearchHit(title!, link!, TruncateSnippet(extract, 750), "wikipedia")));
            }

            return ordered.OrderBy(p => p.Index).Take(3).Select(p => p.Hit).ToArray();
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException)
        {
            return [];
        }
    }

    internal static IReadOnlyList<WebSearchHit> ParseRssHits(string xml, string kind, int maxItems)
    {
        try
        {
            var doc = XDocument.Parse(xml, LoadOptions.None);
            var items = doc.Descendants("item").Take(maxItems);
            var hits = new List<WebSearchHit>();
            foreach (var item in items)
            {
                var title = CollapseWhitespace(item.Element("title")?.Value ?? "");
                var link = item.Element("link")?.Value?.Trim() ?? "";
                if (!IsSafeWebUrl(link) || string.IsNullOrWhiteSpace(title))
                    continue;

                var pubDate = CollapseWhitespace(item.Element("pubDate")?.Value ?? "");
                var sourceName = CollapseWhitespace(item.Element("source")?.Value ?? "");
                var desc = CollapseWhitespace(StripHtml(item.Element("description")?.Value ?? ""));

                string snippet;
                if (kind == "news")
                {
                    var meta = string.Join(" · ", new[] { sourceName, pubDate }.Where(s => s.Length > 0));
                    snippet = string.IsNullOrEmpty(meta) ? title : $"{title} ({meta})";
                }
                else
                {
                    snippet = string.IsNullOrEmpty(desc) ? title : TruncateSnippet(desc, 420);
                }

                hits.Add(new WebSearchHit(title, link, snippet, kind));
            }

            return hits;
        }
        catch
        {
            return [];
        }
    }

    internal static IReadOnlyList<WebSearchHit> ParseDuckDuckGoHits(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root)
                return [];

            var hits = new List<WebSearchHit>();
            var absText = CollapseWhitespace(root["AbstractText"]?.GetValue<string>() ?? "");
            var absUrl = root["AbstractURL"]?.GetValue<string>() ?? "";
            var heading = CollapseWhitespace(root["Heading"]?.GetValue<string>() ?? "");
            if (!string.IsNullOrWhiteSpace(absText) && IsSafeWebUrl(absUrl))
            {
                hits.Add(new WebSearchHit(
                    string.IsNullOrEmpty(heading) ? HostTitle(absUrl) : heading,
                    absUrl,
                    TruncateSnippet(absText, 450),
                    "instant"));
            }

            if (root["RelatedTopics"] is JsonArray topics)
            {
                foreach (var topicNode in topics)
                {
                    if (hits.Count >= 3) break;
                    if (topicNode is not JsonObject topic) continue;
                    var firstUrl = topic["FirstURL"]?.GetValue<string>() ?? "";
                    var text = CollapseWhitespace(topic["Text"]?.GetValue<string>() ?? "");
                    if (!IsSafeWebUrl(firstUrl) || string.IsNullOrWhiteSpace(text)) continue;

                    var dash = text.IndexOf(" - ", StringComparison.Ordinal);
                    var title = dash > 0 && dash <= 80 ? text[..dash] : HostTitle(firstUrl);
                    hits.Add(new WebSearchHit(title, firstUrl, TruncateSnippet(text, 350), "web"));
                }
            }

            return hits;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>Parses a Gemini <c>generateContent</c> response JSON payload into a clean report + deduplicated sources.</summary>
    public static ResearchReport ParseResponse(string question, string jsonText) =>
        ParseResponseCore(question, jsonText, fallbackHits: null);

    /// <summary>Parses a fallback synthesis Gemini payload and maps cited <c>USED_SOURCES:</c> indices to <paramref name="hits"/>.</summary>
    public static ResearchReport ParseSynthesisResponse(
        string question,
        string jsonText,
        IReadOnlyList<WebSearchHit> hits) =>
        ParseResponseCore(question, jsonText, hits);

    private static ResearchReport ParseResponseCore(
        string question,
        string jsonText,
        IReadOnlyList<WebSearchHit>? fallbackHits)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(jsonText);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException)
        {
            throw new ResearchException(ResearchError.Failed($"invalid response JSON: {e.Message}"));
        }

        var candidate = (root?["candidates"] as JsonArray)?.FirstOrDefault() as JsonObject;
        if (candidate is null)
        {
            var errMsg = root?["error"]?["message"]?.GetValue<string>();
            throw new ResearchException(ResearchError.Failed(errMsg ?? "empty answer"));
        }

        var textBuilder = new StringBuilder();
        if (candidate["content"]?["parts"] is JsonArray parts)
        {
            foreach (var partNode in parts)
            {
                if (partNode is not JsonObject part) continue;
                if (part["thought"]?.GetValue<bool>() == true) continue;
                var piece = part["text"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(piece))
                    textBuilder.Append(piece);
            }
        }

        var rawText = textBuilder.ToString();
        IReadOnlyList<int>? usedIndices = null;
        if (fallbackHits is not null)
            (rawText, usedIndices) = ExtractAndStripUsedSourcesFooter(rawText);

        var cleaned = CleanReportText(rawText);
        var blocks = cleaned
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();

        if (blocks.Length == 0)
            throw new ResearchException(ResearchError.Failed("empty answer"));

        var title = blocks[0];
        var paragraphs = blocks.Skip(1).Take(MaxParagraphs).ToArray();
        var sources = fallbackHits is null
            ? ExtractSources(candidate)
            : SelectFallbackSources(fallbackHits, usedIndices);

        return new ResearchReport(question, title, paragraphs, sources);
    }

    internal static (string BodyText, IReadOnlyList<int>? Indices) ExtractAndStripUsedSourcesFooter(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return ("", null);

        var lines = raw.Replace("\r\n", "\n").Split('\n').ToList();
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i].Trim().Trim('*', '`', ' ');
            if (line.Length == 0) continue;

            var match = UsedSourcesFooterRegex().Match(line);
            if (!match.Success) break;

            lines.RemoveAt(i);
            var parsed = NumberRegex().Matches(match.Groups[1].Value)
                .Select(m => int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) ? idx : -1)
                .Where(idx => idx > 0)
                .Distinct()
                .ToArray();
            return (string.Join("\n", lines), parsed);
        }

        return (raw, null);
    }

    private static List<ResearchSource> SelectFallbackSources(
        IReadOnlyList<WebSearchHit> hits,
        IReadOnlyList<int>? usedIndices)
    {
        var sources = new List<ResearchSource>(MaxSources);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddHit(WebSearchHit hit)
        {
            if (sources.Count >= MaxSources) return;
            var cleanedUrl = CleanUrl(hit.Url);
            if (!IsSafeWebUrl(cleanedUrl) || !seen.Add(cleanedUrl)) return;
            var title = string.IsNullOrWhiteSpace(hit.Title) ? HostTitle(cleanedUrl) : hit.Title.Trim();
            sources.Add(new ResearchSource(title, cleanedUrl));
        }

        if (usedIndices is { Count: > 0 })
        {
            foreach (var oneBased in usedIndices)
            {
                if (oneBased >= 1 && oneBased <= hits.Count)
                    TryAddHit(hits[oneBased - 1]);
            }
        }

        if (sources.Count == 0)
        {
            foreach (var hit in hits)
                TryAddHit(hit);
        }

        return sources;
    }

    /// <summary>Strips inline markdown/citation artifacts matching <c>Mac/WebResearch.swift</c>.</summary>
    public static string CleanReportText(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var text = ParenMarkdownLinkRegex().Replace(raw, "");
        text = MarkdownLinkRegex().Replace(text, "$1");
        text = BracketUrlRegex().Replace(text, "");
        return text.Replace("**", "").Replace("#", "");
    }

    /// <summary>Removes <c>utm_*</c> tracking parameters added by search tools while keeping other query args.</summary>
    public static string CleanUrl(string link)
    {
        if (string.IsNullOrWhiteSpace(link)) return "";
        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri)) return link.Trim();
        if (string.IsNullOrEmpty(uri.Query)) return uri.AbsoluteUri;

        var rawQuery = uri.Query.TrimStart('?');
        var kept = rawQuery
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair =>
            {
                var eq = pair.IndexOf('=');
                var name = eq >= 0 ? pair[..eq] : pair;
                var decoded = Uri.UnescapeDataString(name);
                return !decoded.Equals("utm_source", StringComparison.OrdinalIgnoreCase)
                    && !decoded.StartsWith("utm_", StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();

        var builder = new UriBuilder(uri)
        {
            Query = kept.Length == 0 ? "" : string.Join("&", kept),
        };
        return builder.Uri.AbsoluteUri;
    }

    /// <summary>True only for safe external web URLs (<c>http</c> or <c>https</c>).</summary>
    public static bool IsSafeWebUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
         uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    private static List<ResearchSource> ExtractSources(JsonObject candidate)
    {
        var sources = new List<ResearchSource>(MaxSources);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (candidate["groundingMetadata"]?["groundingChunks"] is JsonArray chunks)
        {
            foreach (var chunkNode in chunks)
            {
                if (sources.Count >= MaxSources) break;
                var web = (chunkNode as JsonObject)?["web"] as JsonObject;
                var rawUrl = web?["uri"]?.GetValue<string>() ?? web?["url"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(rawUrl)) continue;

                var cleanedUrl = CleanUrl(rawUrl);
                if (!IsSafeWebUrl(cleanedUrl) || !seen.Add(cleanedUrl)) continue;

                var title = web?["title"]?.GetValue<string>()?.Trim();
                if (string.IsNullOrWhiteSpace(title))
                    title = HostTitle(cleanedUrl);
                sources.Add(new ResearchSource(title!, cleanedUrl));
            }
        }

        return sources;
    }

    private static string HostTitle(string cleanedUrl) =>
        Uri.TryCreate(cleanedUrl, UriKind.Absolute, out var parsed) && !string.IsNullOrWhiteSpace(parsed.Host)
            ? parsed.Host
            : cleanedUrl;

    private static string StripHtml(string raw) =>
        string.IsNullOrEmpty(raw) ? "" : WebUtility.HtmlDecode(HtmlTagRegex().Replace(raw, " "));

    private static string CollapseWhitespace(string raw) =>
        string.IsNullOrWhiteSpace(raw) ? "" : WhitespaceRegex().Replace(WebUtility.HtmlDecode(raw).Trim(), " ");

    private static string TruncateSnippet(string raw, int max) =>
        raw.Length <= max ? raw : raw[..max].TrimEnd() + "…";

    [GeneratedRegex(@"\s*\(\[[^\]]*\]\([^)]*\)\)")]
    private static partial Regex ParenMarkdownLinkRegex();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\s*\[https?://[^\]]*\]")]
    private static partial Regex BracketUrlRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^USED_SOURCES\s*:\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex UsedSourcesFooterRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();
}
