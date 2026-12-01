using System.Net;
using System.Text;
using Playnite.Core.Plugins;
using Playnite.Desktop.Plugins;
using Xunit;

namespace Playnite.Smoke.Tests;

public sealed class SteamNewsFeedProviderTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static InMemoryPluginSettingsStore EnabledStore()
    {
        var store = new InMemoryPluginSettingsStore();
        store.Set(PluginHost.HostStatePluginId, SteamNewsFeedProvider.EnabledSettingKey, "true");
        return store;
    }

    private static SteamNewsFeedProvider Provider(
        HttpMessageHandler handler,
        IPluginSettingsStore? store = null,
        TimeProvider? clock = null,
        TimeSpan? timeout = null) =>
        new(
            new HttpClient(handler),
            store ?? EnabledStore(),
            clock ?? new MutableTimeProvider(Anchor),
            requestTimeout: timeout);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabled_provider_never_sends_a_request(bool forceRefresh)
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(Rss2(1))));
        var provider = Provider(handler, new InMemoryPluginSettingsStore());

        var result = await provider.GetNewsAsync(new NewsFeedRequest(forceRefresh), token);

        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(NewsFeedState.Unavailable, result.State);
        Assert.Empty(result.Items);
        Assert.Contains("off", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Enabling_the_setting_is_read_on_every_request()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(Rss2(1))));
        var store = new InMemoryPluginSettingsStore();
        var provider = Provider(handler, store);

        Assert.Equal(NewsFeedState.Unavailable,
            (await provider.GetNewsAsync(new NewsFeedRequest(), token)).State);
        Assert.Equal(0, handler.RequestCount);

        store.Set(PluginHost.HostStatePluginId, SteamNewsFeedProvider.EnabledSettingKey, "true");
        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(NewsFeedState.Available, result.State);
        Assert.Single(result.Items);

        store.Set(PluginHost.HostStatePluginId, SteamNewsFeedProvider.EnabledSettingKey, "false");
        var disabledAgain = await provider.GetNewsAsync(new NewsFeedRequest(ForceRefresh: true), token);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(NewsFeedState.Unavailable, disabledAgain.State);
        Assert.Empty(disabledAgain.Items);
    }

    [Fact]
    public void Construction_and_setup_make_no_request()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(Rss2(1))));
        var provider = Provider(handler);
        var context = new PluginContext(
            SteamNewsFeedProvider.PluginId,
            PluginSurface.Fullscreen,
            TimeProvider.System,
            EnabledStore());
        var registration = provider.Setup(context);

        Assert.Single(registration.NewsFeedProviders);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task Rss2_feed_is_parsed_sanitized_sorted_and_targets_the_fixed_endpoint()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(Rss2(3))));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(newsEndpoint(), handler.LastUri);
        Assert.Equal(NewsFeedState.Available, result.State);
        Assert.False(result.Stale);
        Assert.Equal(Anchor, result.ObservedAt);
        Assert.Equal(3, result.Items.Count);
        Assert.Equal("Story 3", result.Items[0].Title);
        Assert.Equal("Story 1", result.Items[^1].Title);
        Assert.Equal("Example", result.Items[0].Source);
        Assert.Equal("https://example.com/news/3", result.Items[0].LinkUrl);
        Assert.Contains("read more", result.Items[0].Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<", result.Items[0].Summary);
        Assert.DoesNotContain("alert", result.Items[0].Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([10800L, 7200L, 3600L],
            result.Items.Select(item => item.PublishedAt.ToUnixTimeSeconds() - Anchor.ToUnixTimeSeconds()).ToArray());
    }

    [Fact]
    public async Task Atom_feed_uses_alternate_https_links_and_plain_text_summary()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(AtomFeed())));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(NewsFeedState.Available, result.State);
        var item = Assert.Single(result.Items);
        Assert.Equal("Atom story", item.Title);
        Assert.Equal("Atom Source", item.Source);
        Assert.Equal("https://example.com/atom", item.LinkUrl);
        Assert.Contains("Hello world", item.Summary);
        Assert.DoesNotContain("script", item.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Rss1_rdf_feed_like_the_steam_endpoint_is_parsed()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(Rss1Feed())));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(NewsFeedState.Available, result.State);
        var item = Assert.Single(result.Items);
        Assert.Equal("Team Fortress 2 Update Released", item.Title);
        Assert.Equal("Valve", item.Source);
        Assert.Equal("https://store.steampowered.com/news/295560/", item.LinkUrl);
        Assert.Equal(new DateTimeOffset(2026, 11, 25, 18, 57, 0, TimeSpan.FromHours(-8)), item.PublishedAt);
        Assert.Contains("Fixed clients", item.Summary);
        Assert.DoesNotContain("<br", item.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Feed_items_are_capped_at_twenty_newest()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(Rss2(25))));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(NewsFeedLimits.MaxItems, result.Items.Count);
        Assert.Equal("Story 25", result.Items[0].Title);
        Assert.Equal("Story 6", result.Items[^1].Title);
    }

    [Fact]
    public async Task Empty_feed_is_an_honest_empty_snapshot()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(Rss2(0))));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(NewsFeedState.Empty, result.State);
        Assert.Empty(result.Items);
        Assert.False(result.Stale);
    }

    [Fact]
    public async Task Cache_expires_after_thirty_minutes_and_refresh_bypasses_it()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(Rss2(1))));
        var clock = new MutableTimeProvider(Anchor);
        var provider = Provider(handler, clock: clock);

        await provider.GetNewsAsync(new NewsFeedRequest(), token);
        clock.Advance(TimeSpan.FromMinutes(29));
        await provider.GetNewsAsync(new NewsFeedRequest(), token);
        Assert.Equal(1, handler.RequestCount);

        clock.Advance(TimeSpan.FromMinutes(2));
        await provider.GetNewsAsync(new NewsFeedRequest(), token);
        Assert.Equal(2, handler.RequestCount);

        await provider.GetNewsAsync(new NewsFeedRequest(ForceRefresh: true), token);
        Assert.Equal(3, handler.RequestCount);
    }

    [Fact]
    public async Task Conditional_headers_are_sent_and_not_modified_reuses_the_cached_items()
    {
        var token = TestContext.Current.CancellationToken;
        var modified = false;
        var handler = new StubHandler((request, _) =>
        {
            if (!modified)
            {
                var response = Ok(Rss2(2));
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"feed-1\"");
                response.Content.Headers.LastModified =
                    new DateTimeOffset(2026, 12, 1, 11, 55, 0, TimeSpan.Zero);
                return Task.FromResult(response);
            }

            Assert.Equal("\"feed-1\"", request.Headers.IfNoneMatch.ToString());
            Assert.Equal(
                new DateTimeOffset(2026, 12, 1, 11, 55, 0, TimeSpan.Zero),
                request.Headers.IfModifiedSince);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
        });
        var clock = new MutableTimeProvider(Anchor);
        var provider = Provider(handler, clock: clock);

        var first = await provider.GetNewsAsync(new NewsFeedRequest(), token);
        Assert.Equal(2, first.Items.Count);

        modified = true;
        clock.Advance(TimeSpan.FromMinutes(31));
        var second = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(2, second.Items.Count);
        Assert.False(second.Stale);
        Assert.Equal(clock.GetUtcNow(), second.ObservedAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Non_success_status_is_unavailable(HttpStatusCode status)
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(Rss2(1)) }));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(NewsFeedState.Unavailable, result.State);
        Assert.Empty(result.Items);
        Assert.NotNull(result.Error);
    }

    [Theory]
    [InlineData("<rss><channel><item><title>Broken")]
    [InlineData("<html><body>not a feed</body></html>")]
    [InlineData("")]
    public async Task Malformed_or_unsupported_documents_are_unavailable(string body)
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(body)));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(NewsFeedState.Unavailable, result.State);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Oversized_content_length_and_streamed_bodies_are_rejected()
    {
        var token = TestContext.Current.CancellationToken;
        var byLength = new StubHandler((_, _) =>
        {
            var body = Rss2(1);
            var response = Ok(body);
            response.Content.Headers.ContentLength = SteamNewsFeedProvider.MaxResponseBytes + 1;
            return Task.FromResult(response);
        });
        var first = await Provider(byLength).GetNewsAsync(new NewsFeedRequest(), token);
        Assert.Equal(NewsFeedState.Unavailable, first.State);

        var streamed = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnboundedContent(SteamNewsFeedProvider.MaxResponseBytes + 4096),
        }));
        var second = await Provider(streamed).GetNewsAsync(new NewsFeedRequest(), token);
        Assert.Equal(NewsFeedState.Unavailable, second.State);
    }

    [Fact]
    public async Task Timeout_is_unavailable()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Ok(Rss2(1));
        });
        var provider = Provider(handler, timeout: TimeSpan.FromMilliseconds(50));

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(NewsFeedState.Unavailable, result.State);
        Assert.Empty(result.Items);
    }

    [Theory]
    [InlineData("<!DOCTYPE rss [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]>" +
        "<rss version=\"2.0\"><channel><item><title>&xxe;</title>" +
        "<link>https://example.com/x</link><pubDate>Tue, 01 Dec 2026 12:00:00 +0000</pubDate>" +
        "</item></channel></rss>")]
    [InlineData("<!DOCTYPE rss SYSTEM \"https://example.invalid/evil.dtd\">" +
        "<rss version=\"2.0\"><channel></channel></rss>")]
    public async Task Dtd_entity_and_external_resolution_are_rejected(string body)
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(body)));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(NewsFeedState.Unavailable, result.State);
        Assert.Empty(result.Items);
        Assert.DoesNotContain("root:", string.Join(" ", result.Items.Select(item => item.Summary)));
    }

    [Fact]
    public async Task Overly_deep_documents_are_rejected()
    {
        var token = TestContext.Current.CancellationToken;
        var nested = string.Concat(Enumerable.Repeat("<x>", 40)) + "deep"
            + string.Concat(Enumerable.Repeat("</x>", 40));
        var body = $"<rss version=\"2.0\"><channel><item><title>Deep</title>" +
            $"<link>https://example.com/deep</link>{nested}" +
            "<pubDate>Tue, 01 Dec 2026 12:00:00 +0000</pubDate></item></channel></rss>";
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(body)));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(NewsFeedState.Unavailable, result.State);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task One_bad_item_is_isolated_and_the_other_items_still_render()
    {
        var token = TestContext.Current.CancellationToken;
        const string body = """
            <rss version="2.0"><channel>
              <item><title>Good one</title><link>https://example.com/1</link>
                <pubDate>Tue, 01 Dec 2026 12:00:00 +0000</pubDate></item>
              <item><title></title><link>https://example.com/2</link>
                <pubDate>Tue, 01 Dec 2026 11:00:00 +0000</pubDate></item>
              <item><title>Bad date</title><link>https://example.com/3</link>
                <pubDate>not-a-date</pubDate></item>
              <item><title>Bad link</title><link>javascript:alert(1)</link>
                <pubDate>Tue, 01 Dec 2026 10:00:00 +0000</pubDate></item>
              <item><title>Good two</title><link>https://example.com/4</link>
                <pubDate>Tue, 01 Dec 2026 09:00:00 +0000</pubDate></item>
            </channel></rss>
            """;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(body)));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(NewsFeedState.Available, result.State);
        Assert.Equal(["Good one", "Good two"], result.Items.Select(item => item.Title).ToArray());
    }

    [Fact]
    public async Task Html_markup_scripts_and_images_never_reach_the_summary()
    {
        var token = TestContext.Current.CancellationToken;
        var summary = "<p>Read <b>more</b></p><script>alert('x')</script>" +
            "<img src=\"https://evil.invalid/a.png\" alt=\"tracker\"/>" +
            "<style>.bad{}</style><p>" + new string('x', 900) + "</p>";
        var body = $"""
            <rss version="2.0"><channel>
              <item><title><![CDATA[<b>Story</b>]]></title>
                <link>https://example.com/1</link>
                <pubDate>Tue, 01 Dec 2026 12:00:00 +0000</pubDate>
                <description><![CDATA[{summary}]]></description></item>
            </channel></rss>
            """;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(body)));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        var item = Assert.Single(result.Items);
        Assert.Equal("Story", item.Title);
        Assert.DoesNotContain("<", item.Summary);
        Assert.DoesNotContain("script", item.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tracker", item.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alert", item.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(item.Summary.Length, 1, NewsFeedLimits.MaxSummaryLength);
    }

    [Theory]
    [InlineData("http://example.com/insecure")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,hello")]
    [InlineData("https://user:pass@example.com/")]
    [InlineData("https://example.com:8443/")]
    [InlineData("/relative")]
    public async Task Non_https_or_unsafe_links_are_not_exposed(string link)
    {
        var token = TestContext.Current.CancellationToken;
        var body = $"""
            <rss version="2.0"><channel>
              <item><title>Unsafe</title><link>{link}</link>
                <pubDate>Tue, 01 Dec 2026 12:00:00 +0000</pubDate></item>
              <item><title>Safe</title><link>https://example.com/safe</link>
                <pubDate>Tue, 01 Dec 2026 11:00:00 +0000</pubDate></item>
            </channel></rss>
            """;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(body)));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        var item = Assert.Single(result.Items);
        Assert.Equal("Safe", item.Title);
        Assert.Equal("https://example.com/safe", item.LinkUrl);
    }

    [Fact]
    public void NormalizeLink_accepts_only_absolute_default_port_https_without_user_info()
    {
        Assert.Equal("https://example.com/news/1", SteamNewsFeedProvider.NormalizeLink("https://example.com/news/1"));
        Assert.Equal("https://example.com/news/1", SteamNewsFeedProvider.NormalizeLink("  https://example.com/news/1  "));
        Assert.Null(SteamNewsFeedProvider.NormalizeLink(null));
        Assert.Null(SteamNewsFeedProvider.NormalizeLink(" "));
        Assert.Null(SteamNewsFeedProvider.NormalizeLink("http://example.com/"));
        Assert.Null(SteamNewsFeedProvider.NormalizeLink("javascript:alert(1)"));
        Assert.Null(SteamNewsFeedProvider.NormalizeLink("https://user@example.com/"));
        Assert.Null(SteamNewsFeedProvider.NormalizeLink("https://example.com:4433/"));
        Assert.Null(SteamNewsFeedProvider.NormalizeLink("https://example.com/" + new string('a', 2048)));
        Assert.Null(SteamNewsFeedProvider.NormalizeLink("https://example.com/\nnews"));
    }

    [Fact]
    public async Task Malformed_opt_in_values_default_to_off()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(Rss2(1))));
        var store = new InMemoryPluginSettingsStore();
        store.Set(PluginHost.HostStatePluginId, SteamNewsFeedProvider.EnabledSettingKey, "yes");
        var provider = Provider(handler, store);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(NewsFeedState.Unavailable, result.State);
    }

    [Fact]
    public async Task Not_modified_without_a_cache_is_unavailable()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified)));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(NewsFeedState.Unavailable, result.State);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Duplicate_ids_do_not_render_twice()
    {
        var token = TestContext.Current.CancellationToken;
        const string body = """
            <rss version="2.0"><channel>
              <item><title>First</title><link>https://example.com/1</link><guid>same</guid>
                <pubDate>Tue, 01 Dec 2026 12:00:00 +0000</pubDate></item>
              <item><title>Second</title><link>https://example.com/2</link><guid>same</guid>
                <pubDate>Tue, 01 Dec 2026 11:00:00 +0000</pubDate></item>
            </channel></rss>
            """;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(body)));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        var item = Assert.Single(result.Items);
        Assert.Equal("First", item.Title);
    }

    [Fact]
    public async Task Title_and_source_are_bounded()
    {
        var token = TestContext.Current.CancellationToken;
        var longText = new string('x', 600);
        var body = $"""
            <rss version="2.0"><channel>
              <item><title>{longText}</title><link>https://example.com/1</link>
                <author>{longText}</author>
                <pubDate>Tue, 01 Dec 2026 12:00:00 +0000</pubDate></item>
            </channel></rss>
            """;
        var handler = new StubHandler((_, _) => Task.FromResult(Ok(body)));
        var provider = Provider(handler);

        var result = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        var item = Assert.Single(result.Items);
        Assert.Equal(NewsFeedLimits.MaxTitleLength, item.Title.Length);
        Assert.Equal(NewsFeedLimits.MaxSourceLength, item.Source.Length);
    }

    [Fact]
    public async Task Failure_after_success_returns_last_known_items_with_their_age()
    {
        var token = TestContext.Current.CancellationToken;
        var fail = false;
        var handler = new StubHandler((_, _) => Task.FromResult(
            fail
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Ok(Rss2(2))));
        var clock = new MutableTimeProvider(Anchor);
        var provider = Provider(handler, clock: clock);

        var fresh = await provider.GetNewsAsync(new NewsFeedRequest(), token);
        Assert.False(fresh.Stale);

        clock.Advance(TimeSpan.FromMinutes(31));
        fail = true;
        var stale = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(2, handler.RequestCount);
        Assert.True(stale.Stale);
        Assert.Equal(NewsFeedState.Available, stale.State);
        Assert.Equal(2, stale.Items.Count);
        Assert.Equal(Anchor, stale.ObservedAt);
        Assert.NotNull(stale.Error);
    }

    [Fact]
    public async Task Backoff_skips_requests_until_it_expires_but_force_refresh_retries()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var clock = new MutableTimeProvider(Anchor);
        var provider = Provider(handler, clock: clock);

        var first = await provider.GetNewsAsync(new NewsFeedRequest(), token);
        var second = await provider.GetNewsAsync(new NewsFeedRequest(), token);

        Assert.Equal(NewsFeedState.Unavailable, first.State);
        Assert.Equal(NewsFeedState.Unavailable, second.State);
        Assert.Equal(1, handler.RequestCount);

        clock.Advance(TimeSpan.FromMinutes(1));
        await provider.GetNewsAsync(new NewsFeedRequest(), token);
        Assert.Equal(1, handler.RequestCount);

        await provider.GetNewsAsync(new NewsFeedRequest(ForceRefresh: true), token);
        Assert.Equal(2, handler.RequestCount);

        clock.Advance(TimeSpan.FromMinutes(3));
        await provider.GetNewsAsync(new NewsFeedRequest(), token);
        Assert.Equal(3, handler.RequestCount);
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
            return Ok(Rss2(1));
        });
        var provider = Provider(handler);

        var first = provider.GetNewsAsync(new NewsFeedRequest(), token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var second = provider.GetNewsAsync(new NewsFeedRequest(), token);
        release.SetResult();

        var results = await Task.WhenAll(first, second);
        Assert.Equal(1, handler.RequestCount);
        Assert.All(results, result => Assert.Equal(NewsFeedState.Available, result.State));
        Assert.All(results, result => Assert.Single(result.Items));
    }

    [Fact]
    public async Task A_cancelled_waiter_does_not_duplicate_the_shared_request()
    {
        var token = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return Ok(Rss2(1));
        });
        var provider = Provider(handler);
        using var firstCancellation = new CancellationTokenSource();

        var first = provider.GetNewsAsync(new NewsFeedRequest(), firstCancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var second = provider.GetNewsAsync(new NewsFeedRequest(), token);
        firstCancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.SetResult();

        var result = await second;
        Assert.Equal(NewsFeedState.Available, result.State);
        Assert.Equal(1, handler.RequestCount);
    }

    private static Uri newsEndpoint() => new(SteamNewsFeedProvider.SteamNewsFeedEndpoint);

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/xml"),
    };

    private static string Rss2(int count)
    {
        var items = new StringBuilder();
        for (var index = 1; index <= count; index++)
        {
            items.Append($"""
                <item>
                  <title>Story {index}</title>
                  <link>https://example.com/news/{index}</link>
                  <guid>story-{index}</guid>
                  <pubDate>{Anchor.AddHours(index).ToString("R", System.Globalization.CultureInfo.InvariantCulture)}</pubDate>
                  <author>Example</author>
                  <description><![CDATA[<p>Read more about story {index}.</p><script>alert(1)</script>]]></description>
                </item>
                """);
        }

        return $"""
            <rss version="2.0"><channel><title>Example feed</title>
            {items}
            </channel></rss>
            """;
    }

    private static string AtomFeed() => """
        <feed xmlns="http://www.w3.org/2005/Atom">
          <title>Atom feed</title>
          <entry>
            <title>Atom story</title>
            <link rel="self" href="https://example.com/ignored"/>
            <link rel="alternate" href="https://example.com/atom"/>
            <id>tag:example.com,2026:atom</id>
            <updated>2026-12-01T10:00:00Z</updated>
            <summary><![CDATA[<p>Hello <b>world</b></p><script>bad()</script>]]></summary>
            <author><name>Atom Source</name></author>
          </entry>
        </feed>
        """;

    private static string Rss1Feed() => """
        <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"
                 xmlns:dc="http://purl.org/dc/elements/1.1/"
                 xmlns:content="http://purl.org/rss/1.0/modules/content/"
                 xmlns="http://purl.org/rss/1.0/">
          <channel rdf:about="https://store.steampowered.com/">
            <title>Steam RSS News Feed</title>
          </channel>
          <item rdf:about="https://store.steampowered.com/news/295560/">
            <title><![CDATA[Team Fortress 2 Update Released]]></title>
            <link><![CDATA[https://store.steampowered.com/news/295560/]]></link>
            <guid>https://store.steampowered.com/news/295560/</guid>
            <pubDate>Wed, 25 Nov 2026 18:57:00 -0800</pubDate>
            <author>Valve</author>
            <dc:date>2026-11-25T18:57:00-0800</dc:date>
            <content:encoded><![CDATA[An update was released.<br/><br><ul><li>Fixed clients not respawning.</ul>]]></content:encoded>
          </item>
        </rdf:RDF>
        """;

    private sealed class UnboundedContent(int byteCount) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new MemoryStream(new byte[byteCount]));
    }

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
