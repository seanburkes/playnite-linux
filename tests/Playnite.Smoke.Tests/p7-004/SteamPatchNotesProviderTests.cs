using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Playnite.Core.Plugins;
using Playnite.Desktop.Plugins;
using Playnite.Desktop.Shell;
using Xunit;

namespace Playnite.Smoke.Tests;

public sealed class SteamPatchNotesProviderTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static GameSupplementRequest Request(uint appId = 220, bool force = false) =>
        new(Guid.NewGuid(), StoreCatalog.SteamPluginId, appId.ToString(), "english", force);

    private static InMemoryPluginSettingsStore EnabledStore()
    {
        var store = new InMemoryPluginSettingsStore();
        store.Set(PluginHost.HostStatePluginId, SteamPatchNotesProvider.EnabledSettingKey, "true");
        return store;
    }

    [Fact]
    public async Task Disabled_provider_never_sends_a_request()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Feed())));
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(client, new InMemoryPluginSettingsStore(),
            new MutableTimeProvider(Anchor));

        var result = await provider.GetSupplementAsync(Request(), token);

        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(GameSupplementState.Unavailable, result.State);
        Assert.Empty(result.Items);
        Assert.Contains("off", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Enabling_the_setting_is_read_on_every_request()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Feed())));
        using var client = new HttpClient(handler);
        var store = new InMemoryPluginSettingsStore();
        var provider = new SteamPatchNotesProvider(client, store, new MutableTimeProvider(Anchor));

        Assert.Equal(0, (await provider.GetSupplementAsync(Request(), token)).Items.Count);
        Assert.Equal(0, handler.RequestCount);

        store.Set(PluginHost.HostStatePluginId, SteamPatchNotesProvider.EnabledSettingKey, "true");
        var result = await provider.GetSupplementAsync(Request(), token);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(GameSupplementState.Available, result.State);
    }

    [Fact]
    public async Task Successful_feed_is_sanitized_bounded_and_cached()
    {
        var token = TestContext.Current.CancellationToken;
        var items = Enumerable.Range(0, 25)
            .Select(index => new NewsItem(
                $"gid-{index:D2}",
                $"Patch {index:D2} <b>fixed</b>",
                $"<p>Notes {index:D2} with &amp; entities</p><script>alert({index})</script>",
                1_760_000_000 - index,
                $"https://store.steampowered.com/news/app/220/view/{index}"))
            .ToArray();
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Feed(items))));
        using var client = new HttpClient(handler);
        var clock = new MutableTimeProvider(Anchor);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), clock);

        var result = await provider.GetSupplementAsync(Request(), token);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(GameSupplementState.Available, result.State);
        Assert.Equal(GameSupplementLimits.MaxItems, result.Items.Count);
        Assert.Equal(Anchor, result.ObservedAt);
        Assert.False(result.Stale);
        Assert.All(result.Items, item => Assert.DoesNotContain("<", item.Title, StringComparison.Ordinal));
        Assert.All(result.Items, item => Assert.DoesNotContain("script", item.Summary, StringComparison.OrdinalIgnoreCase));
        Assert.All(result.Items, item => Assert.True(item.Summary.Length <= GameSupplementLimits.MaxSummaryLength));
        Assert.Equal("https://store.steampowered.com/news/app/220/view/0", result.Items[0].SourceUrl);
        Assert.Equal("Patch 00 fixed", result.Items[0].Title);
        Assert.Contains("Notes 00", result.Items[0].Summary);

        var uri = Assert.IsType<Uri>(handler.LastUri);
        Assert.Equal("https", uri.Scheme);
        Assert.StartsWith("https://api.steampowered.com/ISteamNews/GetNewsForApp/v2/", uri.AbsoluteUri);
        Assert.Contains("appid=220", uri.Query);
        Assert.Contains("count=20", uri.Query);
        Assert.Contains("maxlength=400", uri.Query);
        Assert.Contains("l=english", uri.Query);

        var cached = await provider.GetSupplementAsync(Request(), token);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(result.Items.Count, cached.Items.Count);
    }

    [Fact]
    public async Task Cache_expires_after_thirty_minutes()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Feed())));
        using var client = new HttpClient(handler);
        var clock = new MutableTimeProvider(Anchor);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), clock);

        await provider.GetSupplementAsync(Request(), token);
        clock.Advance(TimeSpan.FromMinutes(29));
        await provider.GetSupplementAsync(Request(), token);
        Assert.Equal(1, handler.RequestCount);

        clock.Advance(TimeSpan.FromMinutes(2));
        await provider.GetSupplementAsync(Request(), token);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task Force_refresh_bypasses_a_fresh_cache()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Feed())));
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        await provider.GetSupplementAsync(Request(), token);
        await provider.GetSupplementAsync(Request(force: true), token);

        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task Mismatched_app_id_response_is_rejected()
    {
        var token = TestContext.Current.CancellationToken;
        var body = new JsonObject
        {
            ["appnews"] = new JsonObject
            {
                ["appid"] = 999,
                ["newsitems"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["gid"] = "gid",
                        ["title"] = "Wrong app",
                        ["contents"] = "Wrong feed.",
                        ["date"] = 1_760_000_000,
                        ["url"] = "https://store.steampowered.com/news/app/999",
                    },
                },
            },
        }.ToJsonString();
        var handler = new StubHandler((_, _) => Task.FromResult(Json(body)));
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var result = await provider.GetSupplementAsync(Request(), token);

        Assert.Equal(GameSupplementState.Unavailable, result.State);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Undated_items_are_skipped_instead_of_claiming_now()
    {
        var token = TestContext.Current.CancellationToken;
        var body = new JsonObject
        {
            ["appnews"] = new JsonObject
            {
                ["appid"] = 220,
                ["newsitems"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["gid"] = "undated",
                        ["title"] = "Undated patch",
                        ["contents"] = "No date.",
                        ["url"] = "https://store.steampowered.com/news/app/220",
                    },
                },
            },
        }.ToJsonString();
        var handler = new StubHandler((_, _) => Task.FromResult(Json(body)));
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var result = await provider.GetSupplementAsync(Request(), token);

        Assert.Equal(GameSupplementState.Empty, result.State);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Html_and_script_content_becomes_bounded_plain_text()
    {
        var token = TestContext.Current.CancellationToken;
        var body = Feed(new NewsItem(
            "gid",
            "<b>Patch</b><script>alert('title')</script>",
            "<img src=x onerror=alert(1)><p>Hello &amp; welcome</p><script>bad()</script>",
            1_760_000_000,
            "https://store.steampowered.com/news/app/220/view/1"));
        var handler = new StubHandler((_, _) => Task.FromResult(Json(body)));
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var result = await provider.GetSupplementAsync(Request(), token);
        var item = Assert.Single(result.Items);

        Assert.Equal("Patch", item.Title);
        Assert.Equal("Hello & welcome", item.Summary);
        Assert.DoesNotContain("<", item.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("<", item.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("alert", item.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Only_steam_https_source_urls_are_kept()
    {
        var token = TestContext.Current.CancellationToken;
        var body = Feed(
            new NewsItem("a", "Allowed", "ok", 1_760_000_003, "https://store.steampowered.com/news/app/220"),
            new NewsItem("b", "Plain http", "ok", 1_760_000_002, "http://store.steampowered.com/news/app/220"),
            new NewsItem("c", "Other host", "ok", 1_760_000_001, "https://evil.example/news"),
            new NewsItem("d", "Script scheme", "ok", 1_760_000_000, "javascript:alert(1)"));
        var handler = new StubHandler((_, _) => Task.FromResult(Json(body)));
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var result = await provider.GetSupplementAsync(Request(), token);

        Assert.Equal(4, result.Items.Count);
        Assert.Equal("https://store.steampowered.com/news/app/220", result.Items.Single(item => item.Id == "a").SourceUrl);
        Assert.Null(result.Items.Single(item => item.Id == "b").SourceUrl);
        Assert.Null(result.Items.Single(item => item.Id == "c").SourceUrl);
        Assert.Null(result.Items.Single(item => item.Id == "d").SourceUrl);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, "{not-json")]
    [InlineData(HttpStatusCode.OK, "{\"appnews\":{\"newsitems\":\"no\"}}")]
    public async Task Non_success_and_malformed_responses_are_unavailable(HttpStatusCode status, string body)
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }));
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var result = await provider.GetSupplementAsync(Request(), token);

        Assert.Equal(GameSupplementState.Unavailable, result.State);
        Assert.Empty(result.Items);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Oversized_responses_are_unavailable()
    {
        var token = TestContext.Current.CancellationToken;
        var oversized = "{\"appnews\":{\"newsitems\":[]}}" + new string(' ', SteamPatchNotesProvider.MaxResponseBytes);
        var handler = new StubHandler((_, _) => Task.FromResult(Json(oversized)));
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var result = await provider.GetSupplementAsync(Request(), token);

        Assert.Equal(GameSupplementState.Unavailable, result.State);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Timeout_is_unavailable()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Json(Feed());
        });
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(
            client,
            EnabledStore(),
            new MutableTimeProvider(Anchor),
            requestTimeout: TimeSpan.FromMilliseconds(50));

        var result = await provider.GetSupplementAsync(Request(), token);

        Assert.Equal(GameSupplementState.Unavailable, result.State);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Failure_after_success_returns_last_known_with_its_age()
    {
        var token = TestContext.Current.CancellationToken;
        var fail = false;
        var handler = new StubHandler((_, _) => Task.FromResult(
            fail ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(Feed())));
        using var client = new HttpClient(handler);
        var clock = new MutableTimeProvider(Anchor);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), clock);

        var fresh = await provider.GetSupplementAsync(Request(), token);
        Assert.False(fresh.Stale);

        clock.Advance(TimeSpan.FromMinutes(31));
        fail = true;
        var stale = await provider.GetSupplementAsync(Request(), token);

        Assert.Equal(2, handler.RequestCount);
        Assert.True(stale.Stale);
        Assert.Equal(GameSupplementState.Available, stale.State);
        Assert.Equal(Anchor, stale.ObservedAt);
        Assert.Equal(fresh.Items.Count, stale.Items.Count);
        Assert.NotNull(stale.Error);
    }

    [Fact]
    public async Task Backoff_skips_requests_until_it_expires()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var client = new HttpClient(handler);
        var clock = new MutableTimeProvider(Anchor);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), clock);

        var first = await provider.GetSupplementAsync(Request(), token);
        var second = await provider.GetSupplementAsync(Request(), token);

        Assert.Equal(GameSupplementState.Unavailable, first.State);
        Assert.Equal(GameSupplementState.Unavailable, second.State);
        Assert.Equal(1, handler.RequestCount);

        clock.Advance(TimeSpan.FromMinutes(6));
        await provider.GetSupplementAsync(Request(), token);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task Caller_cancellation_stops_the_in_flight_request()
    {
        var token = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                canceled.TrySetResult();
                throw;
            }

            return Json(Feed());
        });
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));
        using var cancellation = new CancellationTokenSource();

        var pending = provider.GetSupplementAsync(Request(), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    [Fact]
    public async Task Concurrent_identical_requests_are_coalesced()
    {
        var token = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return Json(Feed());
        });
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var first = provider.GetSupplementAsync(Request(), token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var second = provider.GetSupplementAsync(Request(), token);
        release.SetResult();

        var results = await Task.WhenAll(first, second);
        Assert.Equal(1, handler.RequestCount);
        Assert.All(results, result => Assert.Equal(GameSupplementState.Available, result.State));
    }

    [Fact]
    public async Task Non_steam_and_invalid_app_ids_make_no_request()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Feed())));
        using var client = new HttpClient(handler);
        var provider = new SteamPatchNotesProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var notSteam = await provider.GetSupplementAsync(
            new GameSupplementRequest(Guid.NewGuid(), Guid.Empty, "220"), token);
        var blank = await provider.GetSupplementAsync(
            new GameSupplementRequest(Guid.NewGuid(), StoreCatalog.SteamPluginId, " "), token);
        var numericOnly = await provider.GetSupplementAsync(
            new GameSupplementRequest(Guid.NewGuid(), StoreCatalog.SteamPluginId, "12x"), token);
        var zero = await provider.GetSupplementAsync(
            new GameSupplementRequest(Guid.NewGuid(), StoreCatalog.SteamPluginId, "0"), token);

        Assert.All(new[] { notSteam, blank, numericOnly, zero },
            result => Assert.Equal(GameSupplementState.Unavailable, result.State));
        Assert.Equal(0, handler.RequestCount);
    }

    private static string Feed(params NewsItem[] items)
    {
        var news = new JsonArray();
        foreach (var item in items.Length == 0 ? DefaultItems() : items)
        {
            news.Add(new JsonObject
            {
                ["gid"] = item.Gid,
                ["title"] = item.Title,
                ["url"] = item.Url,
                ["contents"] = item.Contents,
                ["date"] = item.Date,
            });
        }

        return new JsonObject
        {
            ["appnews"] = new JsonObject
            {
                ["appid"] = 220,
                ["newsitems"] = news,
            },
        }.ToJsonString();
    }

    private static NewsItem[] DefaultItems() =>
    [
        new("gid-1", "Newest patch", "Fixed a crash.", 1_760_000_000, "https://store.steampowered.com/news/app/220/view/1"),
        new("gid-2", "Older patch", "Tuned balance.", 1_759_999_000, "https://store.steampowered.com/news/app/220/view/2"),
    ];

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed record NewsItem(string Gid, string Title, string Contents, long Date, string Url);

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private int requestCount;

        public int RequestCount => Volatile.Read(ref requestCount);

        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            LastUri = request.RequestUri;
            return responder(request, cancellationToken);
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan delta) => now += delta;
    }
}
