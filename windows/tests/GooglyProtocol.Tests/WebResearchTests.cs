using System.Net;
using System.Net.Http;
using System.Text;
using GooglyRealtime;
using Xunit;

namespace GooglyProtocol.Tests;

/// <summary>
/// Unit tests for M3.5 WebResearch (Gemini Google Search grounding) and ReportPanel
/// layout, sizing, state machine, source cleaning, and ---REPORT--- formatting.
/// </summary>
public class WebResearchTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request);
        }
    }

    [Fact]
    public async Task ResearchAsync_RequiresKeyAndValidQuestion()
    {
        var client = new WebResearchClient();
        var noKey = await Assert.ThrowsAsync<ResearchException>(() =>
            client.ResearchAsync(null, "Who is PM of India?"));
        Assert.Equal(WebResearchClient.ResearchError.NoKey, noKey.Message);

        var blank = await Assert.ThrowsAsync<ResearchException>(() =>
            client.ResearchAsync("test-key", "   "));
        Assert.Contains("empty question", blank.Message);
    }

    [Fact]
    public async Task ResearchAsync_SendsGoogleSearchRequestAndParsesGroundedReport()
    {
        const string sampleJson = """
        {
          "candidates": [
            {
              "content": {
                "parts": [
                  { "thought": true, "text": "Internal reasoning that must be stripped" },
                  {
                    "text": "# Current Prime Minister of India\n\n**Narendra Modi** is the Prime Minister of India ([wikipedia.org](https://en.wikipedia.org/wiki/Narendra_Modi?utm_source=openai&ref=1)).\n\nHe has served in office since May 2014 [BBC](https://www.bbc.com/news) [https://example.org/raw].\n\nThird detail paragraph.\n\nFourth detail paragraph.\n\nFifth extra paragraph should be dropped."
                  }
                ]
              },
              "groundingMetadata": {
                "groundingChunks": [
                  { "web": { "uri": "https://en.wikipedia.org/wiki/Narendra_Modi?utm_source=google&keep=yes", "title": "Wikipedia" } },
                  { "web": { "uri": "https://en.wikipedia.org/wiki/Narendra_Modi?utm_medium=cpc&keep=yes", "title": "Duplicate Wikipedia" } },
                  { "web": { "uri": "https://pmindia.gov.in/", "title": "" } },
                  { "web": { "uri": "javascript:alert(1)", "title": "Unsafe" } },
                  { "web": { "uri": "https://bbc.com/news", "title": "BBC News" } },
                  { "web": { "uri": "https://reuters.com/world", "title": "Reuters" } },
                  { "web": { "uri": "https://apnews.com/hub", "title": "AP News" } },
                  { "web": { "uri": "https://thehindu.com/news", "title": "Sixth Link Ignored" } }
                ]
              }
            }
          ]
        }
        """;

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sampleJson, Encoding.UTF8, "application/json"),
        });

        var client = new WebResearchClient(handler);
        var report = await client.ResearchAsync("AIza-fake-key", "who is the pm of india", "Chrome / Wikipedia");

        Assert.NotNull(handler.LastRequest);
        Assert.Equal("AIza-fake-key", handler.LastRequest!.Headers.GetValues("x-goog-api-key").Single());
        Assert.Contains("models/gemini-3.5-flash-lite:generateContent", handler.LastRequest.RequestUri!.AbsoluteUri);
        Assert.Contains("\"google_search\"", handler.LastBody);
        Assert.Contains("\"thinkingLevel\":\"LOW\"", handler.LastBody);
        Assert.Contains("Chrome / Wikipedia", handler.LastBody);

        Assert.Equal("Current Prime Minister of India", report.Title);
        Assert.Equal(4, report.Paragraphs.Count);
        Assert.Equal("Narendra Modi is the Prime Minister of India.", report.Paragraphs[0]);
        Assert.Equal("He has served in office since May 2014 BBC.", report.Paragraphs[1]);
        Assert.DoesNotContain("Internal reasoning", report.PlainText);
        Assert.DoesNotContain("Fifth extra paragraph", report.PlainText);

        Assert.Equal(5, report.Sources.Count);
        Assert.Equal("https://en.wikipedia.org/wiki/Narendra_Modi?keep=yes", report.Sources[0].Url);
        Assert.Equal("Wikipedia", report.Sources[0].Title);
        Assert.Equal("pmindia.gov.in", report.Sources[1].Title);
        Assert.DoesNotContain(report.Sources, s => s.Url.StartsWith("javascript:"));
        Assert.DoesNotContain(report.Sources, s => s.Title == "Sixth Link Ignored");
    }

    [Fact]
    public async Task ResearchAsync_SurfacesAuthAndTimeoutFailuresClearly()
    {
        var unauth = new WebResearchClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"error":{"message":"API key invalid"}}""", Encoding.UTF8, "application/json"),
        }));
        var ex = await Assert.ThrowsAsync<ResearchException>(() => unauth.ResearchAsync("bad", "test"));
        Assert.Contains("re-copy it", ex.Message, StringComparison.OrdinalIgnoreCase);

        var timeoutClient = new WebResearchClient(new StubHandler(_ => throw new TaskCanceledException("timeout")));
        var timedOut = await Assert.ThrowsAsync<ResearchException>(() => timeoutClient.ResearchAsync("key", "test"));
        Assert.Equal(WebResearchClient.ResearchError.TimeoutExceeded, timedOut.Message);

        var quotaClient = new WebResearchClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"error":{"code":429,"message":"You exceeded your current quota."}}""", Encoding.UTF8, "application/json"),
        }));
        var quotaEx = await Assert.ThrowsAsync<ResearchException>(() =>
            quotaClient.ResearchAsync("key", "test", model: "gemini-3.8-flash"));
        Assert.Contains("HTTP 429", quotaEx.Message);
        Assert.Contains("You exceeded your current quota.", quotaEx.Message);
        Assert.Contains("gemini-3.5-flash-lite", quotaEx.Message);
        Assert.DoesNotContain("{", quotaEx.Message);
    }

    private static HttpResponseMessage? TryStubSearchFeed(Uri uri) => uri.Host switch
    {
        "en.wikipedia.org" => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            {
              "query": {
                "pages": {
                  "1": { "index": 1, "title": "Miss Universe 2026", "fullurl": "https://en.wikipedia.org/wiki/Miss_Universe_2026", "extract": "The 75th Miss Universe pageant took place in November 2026." }
                }
              }
            }
            """, Encoding.UTF8, "application/json"),
        },
        "news.google.com" => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            <rss version="2.0"><channel>
              <item>
                <title>Jennifer Bareto wins Miss Universe 2026 - WWD</title>
                <link>https://news.google.com/rss/articles/sample123</link>
                <pubDate>Wed, 25 Nov 2026 08:00:00 GMT</pubDate>
                <source url="https://wwd.com">WWD</source>
              </item>
            </channel></rss>
            """, Encoding.UTF8, "application/xml"),
        },
        "www.bing.com" => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            <rss version="2.0"><channel>
              <item>
                <title>Current | Future of Banking</title>
                <link>https://current.com/?utm_source=bing</link>
                <description>Unrelated banking fintech result.</description>
              </item>
            </channel></rss>
            """, Encoding.UTF8, "application/xml"),
        },
        "api.duckduckgo.com" => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"AbstractText":"","AbstractURL":""}""", Encoding.UTF8, "application/json"),
        },
        _ => null,
    };

    [Fact]
    public async Task ResearchAsync_FallsBackToOpenWebSearchWhenNativeSearchIs404()
    {
        var seenHosts = new List<string>();
        var geminiBodies = new List<string>();
        var geminiUris = new List<string>();

        var handler = new StubHandler(req =>
        {
            var uri = req.RequestUri!;
            seenHosts.Add(uri.Host);
            if (TryStubSearchFeed(uri) is { } searchResp) return searchResp;

            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            geminiUris.Add(uri.AbsoluteUri);
            geminiBodies.Add(body);

            if (body.Contains("\"google_search\"", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"error":{"code":404,"message":"models/gemini-2.5-flash-lite is no longer available to new users."}}""", Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                {
                  "candidates": [
                    {
                      "content": {
                        "parts": [
                          {
                            "text": "Miss Universe 2026 Winner\n\nJennifer Bareto won the 75th Miss Universe title in November 2026.\n\n**USED_SOURCES: 2, 1**"
                          }
                        ]
                      }
                    }
                  ]
                }
                """, Encoding.UTF8, "application/json"),
            };
        });

        var client = new WebResearchClient(handler);
        var report = await client.ResearchAsync("AIza-free-key", "current Miss Universe", model: "gemini-2.5-flash-lite");

        Assert.Equal(2, geminiUris.Count);
        Assert.Contains("gemini-2.5-flash-lite", geminiUris[0]);
        Assert.Contains("gemini-3.5-flash-lite", geminiUris[1]);
        Assert.DoesNotContain("\"google_search\"", geminiBodies[1]);
        Assert.Contains("Jennifer Bareto", geminiBodies[1]);

        Assert.Equal("Miss Universe 2026 Winner", report.Title);
        Assert.Single(report.Paragraphs);
        Assert.DoesNotContain("USED_SOURCES", report.PlainText);
        Assert.Equal(2, report.Sources.Count);
        Assert.Equal("https://news.google.com/rss/articles/sample123", report.Sources[0].Url);
        Assert.Equal("https://en.wikipedia.org/wiki/Miss_Universe_2026", report.Sources[1].Url);
        Assert.DoesNotContain(report.Sources, s => s.Url.Contains("current.com"));
        Assert.Contains("news.google.com", seenHosts);
        Assert.Equal("gemini-3.5-flash-lite", report.Model);
        Assert.Equal("open web search", report.Grounding);
    }

    [Fact]
    public async Task ResearchAsync_SlowOrTimedOutNonDefaultModel_FallsBackToDefaultModelAndLogsPath()
    {
        var logs = new List<string>();
        var handler = new StubHandler(req =>
        {
            var uri = req.RequestUri!;
            if (TryStubSearchFeed(uri) is { } searchResp) return searchResp;

            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("\"google_search\"", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":{"code":429,"message":"Search quota 0/0"}}""", Encoding.UTF8, "application/json"),
                };
            }

            // Simulate gemini-3.8-flash stalling/timing out while gemini-3.5-flash-lite answers quickly.
            if (uri.AbsoluteUri.Contains("gemini-3.8-flash", StringComparison.Ordinal))
                throw new TaskCanceledException("simulated 3.8 model timeout");

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                {
                  "candidates": [
                    {
                      "content": {
                        "parts": [
                          { "text": "Miss Universe 2026\n\nJennifer Bareto won the title.\n\nUSED_SOURCES: 2" }
                        ]
                      }
                    }
                  ]
                }
                """, Encoding.UTF8, "application/json"),
            };
        });

        var client = new WebResearchClient(handler) { Log = msg => logs.Add(msg) };
        var report = await client.ResearchAsync("AIza-free-key", "current Miss Universe", model: "gemini-3.8-flash");

        Assert.Equal("Miss Universe 2026", report.Title);
        Assert.Equal("gemini-3.5-flash-lite", report.Model);
        Assert.Equal("open web search", report.Grounding);
        Assert.Contains(logs, l => l.Contains("model gemini-3.8-flash") && l.Contains("HTTP 429"));
        Assert.Contains(logs, l => l.Contains("retrying with gemini-3.5-flash-lite"));
        Assert.Contains(logs, l => l.Contains("synthesis ok (model gemini-3.5-flash-lite"));
    }

    [Fact]
    public async Task ResearchAsync_FreeTier429OnNativeSearch_FallsBackToOpenWebSearch()
    {
        var geminiModels = new List<string>();
        var handler = new StubHandler(req =>
        {
            var uri = req.RequestUri!;
            if (TryStubSearchFeed(uri) is { } searchResp) return searchResp;

            geminiModels.Add(uri.AbsoluteUri);
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("\"google_search\"", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":{"code":429,"message":"Search grounding quota exhausted for Free Tier."}}""", Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                {
                  "candidates": [
                    {
                      "content": {
                        "parts": [
                          {
                            "text": "Miss Universe 2026\n\nJennifer Bareto won Miss Universe 2026.\n\nUSED_SOURCES: 2"
                          }
                        ]
                      }
                    }
                  ]
                }
                """, Encoding.UTF8, "application/json"),
            };
        });

        var client = new WebResearchClient(handler);
        var report = await client.ResearchAsync("AIza-free-key", "current Miss Universe");

        Assert.Equal(2, geminiModels.Count);
        Assert.All(geminiModels, m => Assert.Contains("gemini-3.5-flash-lite", m));
        Assert.Single(report.Sources);
        Assert.Equal("Jennifer Bareto wins Miss Universe 2026 - WWD", report.Sources[0].Title);
    }

    [Fact]
    public void Gemini3And4ResearchModels_IncludeThinkingLevelLow()
    {
        var body25 = WebResearchClient.BuildRequestBody("q", null, "gemini-2.5-flash-lite").ToJsonString();
        Assert.DoesNotContain("thinkingConfig", body25);

        var body38 = WebResearchClient.BuildRequestBody("q", null, "gemini-3.8-flash").ToJsonString();
        Assert.Contains("\"thinkingLevel\":\"LOW\"", body38);

        var body4 = WebResearchClient.BuildRequestBody("q", null, "gemini-4-hydrogen").ToJsonString();
        Assert.Contains("\"thinkingLevel\":\"LOW\"", body4);
    }

    [Fact]
    public void CleanReportText_And_CleanUrl_MatchUpstreamStrippingRules()
    {
        var raw = "**Bold Title**\n\nAnswer ([site.com](https://site.com/a?utm_source=test)) and [link](https://x.com) [https://y.com/foo].";
        var cleaned = WebResearchClient.CleanReportText(raw);
        Assert.Equal("Bold Title\n\nAnswer and link.", cleaned);

        Assert.Equal("https://example.com/page", WebResearchClient.CleanUrl("https://example.com/page?utm_source=gemini"));
        Assert.Equal("https://example.com/page?id=42", WebResearchClient.CleanUrl("https://example.com/page?id=42&utm_medium=web"));
    }

    [Fact]
    public void ReportCardState_And_Layout_MatchUpstreamGeometryAndFormatting()
    {
        var state = new ReportCardState();
        var workArea = new RectBox(0, 0, 1920, 1040);

        state.ShowLoading("pm of india");
        Assert.True(state.IsLoading);
        Assert.False(state.Expanded);
        var loadingSize = ReportLayout.ComputeSize(state, workArea.Height);
        Assert.Equal(new Sz(400, 140), loadingSize);

        var report = new ResearchReport(
            "pm of india",
            "Prime Minister of India",
            [new string('a', 116), "Second paragraph."],
            [new ResearchSource("Gov", "https://pmindia.gov.in")]);

        state.ShowReport(report);
        Assert.False(state.IsLoading);
        Assert.False(state.Expanded);
        var previewSize = ReportLayout.ComputeSize(state, workArea.Height);
        Assert.Equal(new Sz(400, 190), previewSize);

        var topRight = ReportLayout.ComputeTopRightFrame(workArea, previewSize);
        Assert.Equal(1920 - 400 - 24, topRight.X);
        Assert.Equal(24, topRight.Y);

        Assert.True(state.ToggleExpanded());
        var expandedSize = ReportLayout.ComputeSize(state, workArea.Height);
        Assert.Equal(520, expandedSize.Width);
        // 2 lines (ceil(116/58)) + 1 line = 3 lines * 21 + 2*12 + (30 + 22) + 110 = 63 + 24 + 52 + 110 = 249
        Assert.Equal(249, expandedSize.Height);

        var formatted = ReportLayout.FormatToolResult(report);
        Assert.Contains(RealtimeSpec.ReportMarker, formatted);
        Assert.EndsWith(report.PlainText, formatted);

        // Error cards can also expand and use comfortable preview height cleanly.
        state.ShowError("HTTP 429 (quota/rate limit): Quota exceeded.");
        Assert.True(state.CanExpand);
        Assert.False(state.Expanded);
        Assert.Equal(new Sz(400, 190), ReportLayout.ComputeSize(state, workArea.Height));
        Assert.True(state.ToggleExpanded());
        Assert.Equal(520, ReportLayout.ComputeSize(state, workArea.Height).Width);
    }

    [Fact]
    public void ScreenSnapshot_ContextSummary_JoinsDistinctNonEmptyLines()
    {
        var snap = new ScreenSnapshot(new Sz(1000, 800), [
            new ScreenTarget("t1", "Chrome", new RectBox(0, 0, 10, 10)),
            new ScreenTarget("t2", "  ", new RectBox(0, 0, 10, 10)),
            new ScreenTarget("t3", "Wikipedia", new RectBox(0, 0, 10, 10)),
            new ScreenTarget("t4", "Chrome", new RectBox(0, 0, 10, 10)),
        ]);
        Assert.Equal("Chrome / Wikipedia", snap.ContextSummary());
    }
}
