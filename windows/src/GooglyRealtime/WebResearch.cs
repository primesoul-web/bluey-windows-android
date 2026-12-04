using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GooglyRealtime;

/// <summary>One cited web source returned by Gemini Google Search grounding.</summary>
public sealed record ResearchSource(string Title, string Url);

/// <summary>A short researched answer: a title, up to four paragraphs, and up to five sources.
/// Port of <c>Mac/WebResearch.swift</c> <c>ResearchReport</c>.</summary>
public sealed record ResearchReport(
    string Question,
    string Title,
    IReadOnlyList<string> Paragraphs,
    IReadOnlyList<ResearchSource> Sources)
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
    // gemini-2.5-flash-lite includes Free Tier Grounding with Google Search (up to 500 RPD),
    // whereas Gemini 3+/4 search grounding requires a Paid Tier billing account (otherwise HTTP 429).
    public const string DefaultModel = "gemini-2.5-flash-lite";
    public const int MaxParagraphs = 4;
    public const int MaxSources = 5;

    public const string Instructions =
        "Research the question on the web and write a short, friendly report for a busy person. " +
        "First line: a plain title of under eight words. Then one to four short paragraphs (four at most), " +
        "leading with the direct answer, then the most useful details. Plain text only: no markdown, " +
        "no headings, no bullet lists, and no links or citations in the text.";

    private readonly HttpClient _client;
    private readonly string _model;

    public TimeSpan Timeout { get; }

    public WebResearchClient(
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null,
        string? model = null)
    {
        _client = handler is null ? new HttpClient() : new HttpClient(handler);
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

        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = Instructions },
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
            ["tools"] = new JsonArray
            {
                new JsonObject { ["google_search"] = new JsonObject() },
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

    /// <summary>Runs Google-Search-grounded research and returns a structured <see cref="ResearchReport"/>.</summary>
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

        var activeModel = string.IsNullOrWhiteSpace(model) ? _model : model.Trim();
        var body = BuildRequestBody(trimmed, context, activeModel);
        using var request = new HttpRequestMessage(HttpMethod.Post, EndpointFor(activeModel));
        request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey.Trim());
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ResearchException(ResearchError.TimeoutExceeded);
        }
        catch (HttpRequestException e)
        {
            throw new ResearchException(ResearchError.Failed(e.Message));
        }

        using (response)
        {
            var payload = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var explained = RealtimeMinter.Explain((int)response.StatusCode, payload);
                if ((int)response.StatusCode == 429 && SupportsThinkingLevel(activeModel))
                {
                    explained += $" Tip: switch Research model to {DefaultModel} (Free Tier Search) in Gemini API Key & Models…";
                }
                throw new ResearchException(ResearchError.Failed(explained));
            }

            return ParseResponse(trimmed, payload);
        }
    }

    /// <summary>Parses a Gemini <c>generateContent</c> response JSON payload into a clean report + deduplicated sources.</summary>
    public static ResearchReport ParseResponse(string question, string jsonText)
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

        var cleaned = CleanReportText(textBuilder.ToString());
        var blocks = cleaned
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();

        if (blocks.Length == 0)
            throw new ResearchException(ResearchError.Failed("empty answer"));

        var title = blocks[0];
        var paragraphs = blocks.Skip(1).Take(MaxParagraphs).ToArray();
        var sources = ExtractSources(candidate);

        return new ResearchReport(question, title, paragraphs, sources);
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
                {
                    title = Uri.TryCreate(cleanedUrl, UriKind.Absolute, out var parsed) && !string.IsNullOrWhiteSpace(parsed.Host)
                        ? parsed.Host
                        : cleanedUrl;
                }
                sources.Add(new ResearchSource(title!, cleanedUrl));
            }
        }

        return sources;
    }

    [GeneratedRegex(@"\s*\(\[[^\]]*\]\([^)]*\)\)")]
    private static partial Regex ParenMarkdownLinkRegex();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\s*\[https?://[^\]]*\]")]
    private static partial Regex BracketUrlRegex();
}
