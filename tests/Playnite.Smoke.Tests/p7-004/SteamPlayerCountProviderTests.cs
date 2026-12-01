using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Playnite.Core.Plugins;
using Playnite.Desktop.Plugins;
using Playnite.Desktop.Shell;
using Xunit;

namespace Playnite.Smoke.Tests;

public sealed class SteamPlayerCountProviderTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static GamePlayerCountRequest Request(uint appId = 220, bool force = false) =>
        new(Guid.NewGuid(), StoreCatalog.SteamPluginId, appId.ToString(), force);

    private static InMemoryPluginSettingsStore EnabledStore()
    {
        var store = new InMemoryPluginSettingsStore();
        store.Set(PluginHost.HostStatePluginId, SteamPlayerCountProvider.EnabledSettingKey, "true");
        return store;
    }

    [Fact]
    public async Task Disabled_provider_never_sends_a_request()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Count(1234))));
        using var client = new HttpClient(handler);
        var provider = new SteamPlayerCountProvider(client, new InMemoryPluginSettingsStore(),
            new MutableTimeProvider(Anchor));

        var result = await provider.GetPlayerCountAsync(Request(), token);

        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(GamePlayerCountState.Unavailable, result.State);
        Assert.Null(result.PlayerCount);
        Assert.Contains("off", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Enabling_the_setting_is_read_on_every_request()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Count(1234))));
        using var client = new HttpClient(handler);
        var store = new InMemoryPluginSettingsStore();
        var provider = new SteamPlayerCountProvider(client, store, new MutableTimeProvider(Anchor));

        Assert.Equal(GamePlayerCountState.Unavailable,
            (await provider.GetPlayerCountAsync(Request(), token)).State);
        Assert.Equal(0, handler.RequestCount);

        store.Set(PluginHost.HostStatePluginId, SteamPlayerCountProvider.EnabledSettingKey, "true");
        var result = await provider.GetPlayerCountAsync(Request(), token);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(GamePlayerCountState.Available, result.State);
        Assert.Equal(1234, result.PlayerCount);
    }

    [Fact]
    public async Task Successful_response_reports_the_count_and_observation_time()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Count(4321))));
        using var client = new HttpClient(handler);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var result = await provider.GetPlayerCountAsync(Request(), token);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(GamePlayerCountState.Available, result.State);
        Assert.Equal(4321, result.PlayerCount);
        Assert.Equal(Anchor, result.ObservedAt);
        Assert.False(result.Stale);
        Assert.Null(result.Error);

        var uri = Assert.IsType<Uri>(handler.LastUri);
        Assert.Equal("https", uri.Scheme);
        Assert.StartsWith("https://api.steampowered.com/ISteamUserStats/GetNumberOfCurrentPlayers/v1/",
            uri.AbsoluteUri);
        Assert.Contains("appid=220", uri.Query);
        Assert.Contains("format=json", uri.Query);
    }

    [Fact]
    public async Task Cache_expires_after_five_minutes()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Count(1234))));
        using var client = new HttpClient(handler);
        var clock = new MutableTimeProvider(Anchor);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), clock);

        await provider.GetPlayerCountAsync(Request(), token);
        clock.Advance(TimeSpan.FromMinutes(4));
        await provider.GetPlayerCountAsync(Request(), token);
        Assert.Equal(1, handler.RequestCount);

        clock.Advance(TimeSpan.FromMinutes(2));
        await provider.GetPlayerCountAsync(Request(), token);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task Force_refresh_bypasses_a_fresh_cache()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Count(1234))));
        using var client = new HttpClient(handler);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        await provider.GetPlayerCountAsync(Request(), token);
        await provider.GetPlayerCountAsync(Request(force: true), token);

        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task Actual_zero_from_a_successful_response_is_available()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Count(0))));
        using var client = new HttpClient(handler);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var result = await provider.GetPlayerCountAsync(Request(), token);

        Assert.Equal(GamePlayerCountState.Available, result.State);
        Assert.Equal(0, result.PlayerCount);
        Assert.False(result.Stale);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, "{not-json")]
    [InlineData(HttpStatusCode.OK, "{\"response\":{\"player_count\":10}}")]
    [InlineData(HttpStatusCode.OK, "{\"response\":{\"result\":1}}")]
    [InlineData(HttpStatusCode.OK, "{\"response\":{\"result\":0,\"player_count\":10}}")]
    [InlineData(HttpStatusCode.OK, "{\"response\":{\"result\":1,\"player_count\":-5}}")]
    [InlineData(HttpStatusCode.OK, "{\"response\":{\"result\":1,\"player_count\":\"many\"}}")]
    [InlineData(HttpStatusCode.OK, "{\"response\":{\"result\":1,\"player_count\":2147483648}}")]
    [InlineData(HttpStatusCode.OK, "[]")]
    public async Task Failures_and_malformed_responses_are_unavailable_without_a_count(
        HttpStatusCode status,
        string body)
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }));
        using var client = new HttpClient(handler);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var result = await provider.GetPlayerCountAsync(Request(), token);

        Assert.Equal(GamePlayerCountState.Unavailable, result.State);
        Assert.Null(result.PlayerCount);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Oversized_responses_are_unavailable()
    {
        var token = TestContext.Current.CancellationToken;
        var oversized = "{}" + new string(' ', SteamPlayerCountProvider.MaxResponseBytes);
        var handler = new StubHandler((_, _) => Task.FromResult(Json(oversized)));
        using var client = new HttpClient(handler);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var result = await provider.GetPlayerCountAsync(Request(), token);

        Assert.Equal(GamePlayerCountState.Unavailable, result.State);
        Assert.Null(result.PlayerCount);
    }

    [Fact]
    public async Task Streamed_response_without_content_length_is_bounded()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnboundedContent(SteamPlayerCountProvider.MaxResponseBytes + 4096),
        }));
        using var client = new HttpClient(handler);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var result = await provider.GetPlayerCountAsync(Request(), token);

        Assert.Equal(GamePlayerCountState.Unavailable, result.State);
        Assert.Null(result.PlayerCount);
    }

    [Fact]
    public async Task Timeout_is_unavailable()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Json(Count(1234));
        });
        using var client = new HttpClient(handler);
        var provider = new SteamPlayerCountProvider(
            client,
            EnabledStore(),
            new MutableTimeProvider(Anchor),
            requestTimeout: TimeSpan.FromMilliseconds(50));

        var result = await provider.GetPlayerCountAsync(Request(), token);

        Assert.Equal(GamePlayerCountState.Unavailable, result.State);
        Assert.Null(result.PlayerCount);
    }

    [Fact]
    public async Task Failure_after_success_returns_last_known_with_its_age()
    {
        var token = TestContext.Current.CancellationToken;
        var fail = false;
        var handler = new StubHandler((_, _) => Task.FromResult(
            fail ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(Count(777))));
        using var client = new HttpClient(handler);
        var clock = new MutableTimeProvider(Anchor);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), clock);

        var fresh = await provider.GetPlayerCountAsync(Request(), token);
        Assert.False(fresh.Stale);

        clock.Advance(TimeSpan.FromMinutes(6));
        fail = true;
        var stale = await provider.GetPlayerCountAsync(Request(), token);

        Assert.Equal(2, handler.RequestCount);
        Assert.True(stale.Stale);
        Assert.Equal(GamePlayerCountState.Available, stale.State);
        Assert.Equal(777, stale.PlayerCount);
        Assert.Equal(Anchor, stale.ObservedAt);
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
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), clock);

        var first = await provider.GetPlayerCountAsync(Request(), token);
        var second = await provider.GetPlayerCountAsync(Request(), token);

        Assert.Equal(GamePlayerCountState.Unavailable, first.State);
        Assert.Equal(GamePlayerCountState.Unavailable, second.State);
        Assert.Null(second.PlayerCount);
        Assert.Equal(1, handler.RequestCount);

        clock.Advance(TimeSpan.FromMinutes(2));
        await provider.GetPlayerCountAsync(Request(), token);
        Assert.Equal(2, handler.RequestCount);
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
            return Json(Count(1234));
        });
        using var client = new HttpClient(handler);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var first = provider.GetPlayerCountAsync(Request(), token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var second = provider.GetPlayerCountAsync(Request(), token);
        release.SetResult();

        var results = await Task.WhenAll(first, second);
        Assert.Equal(1, handler.RequestCount);
        Assert.All(results, result => Assert.Equal(GamePlayerCountState.Available, result.State));
        Assert.All(results, result => Assert.Equal(1234, result.PlayerCount));
    }

    [Fact]
    public async Task Five_minute_cache_and_backoff_are_independent_per_app_id()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((request, _) =>
            Task.FromResult(request.RequestUri!.Query.Contains("appid=220", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Json(Count(42))));
        using var client = new HttpClient(handler);
        var clock = new MutableTimeProvider(Anchor);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), clock);

        var failed = await provider.GetPlayerCountAsync(Request(220), token);
        var succeeded = await provider.GetPlayerCountAsync(Request(999), token);

        Assert.Equal(GamePlayerCountState.Unavailable, failed.State);
        Assert.Equal(GamePlayerCountState.Available, succeeded.State);
        Assert.Equal(42, succeeded.PlayerCount);
        Assert.Equal(2, handler.RequestCount);

        // 220 is backed off while 999 is cached fresh; neither app borrows the other's state.
        await provider.GetPlayerCountAsync(Request(220), token);
        await provider.GetPlayerCountAsync(Request(999), token);
        Assert.Equal(2, handler.RequestCount);

        clock.Advance(TimeSpan.FromMinutes(2));
        await provider.GetPlayerCountAsync(Request(220), token);
        Assert.Equal(3, handler.RequestCount);
    }

    [Fact]
    public async Task Cancelling_one_waiter_does_not_fail_a_live_joiner_or_duplicate_the_request()
    {
        var token = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return Json(Count(1234));
        });
        using var client = new HttpClient(handler);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));
        using var firstCancellation = new CancellationTokenSource();

        var first = provider.GetPlayerCountAsync(Request(), firstCancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var second = provider.GetPlayerCountAsync(Request(), token);
        firstCancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(1, handler.RequestCount);

        release.SetResult();
        var result = await second;
        Assert.Equal(GamePlayerCountState.Available, result.State);
        Assert.Equal(1234, result.PlayerCount);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Non_steam_and_invalid_app_ids_make_no_request()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => Task.FromResult(Json(Count(1234))));
        using var client = new HttpClient(handler);
        var provider = new SteamPlayerCountProvider(client, EnabledStore(), new MutableTimeProvider(Anchor));

        var notSteam = await provider.GetPlayerCountAsync(
            new GamePlayerCountRequest(Guid.NewGuid(), Guid.Empty, "220"), token);
        var blank = await provider.GetPlayerCountAsync(
            new GamePlayerCountRequest(Guid.NewGuid(), StoreCatalog.SteamPluginId, " "), token);
        var numericOnly = await provider.GetPlayerCountAsync(
            new GamePlayerCountRequest(Guid.NewGuid(), StoreCatalog.SteamPluginId, "12x"), token);
        var zero = await provider.GetPlayerCountAsync(
            new GamePlayerCountRequest(Guid.NewGuid(), StoreCatalog.SteamPluginId, "0"), token);

        Assert.All(new[] { notSteam, blank, numericOnly, zero },
            result => Assert.Equal(GamePlayerCountState.Unavailable, result.State));
        Assert.All(new[] { notSteam, blank, numericOnly, zero },
            result => Assert.Null(result.PlayerCount));
        Assert.Equal(0, handler.RequestCount);
    }

    private static string Count(int playerCount) =>
        new JsonObject
        {
            ["response"] = new JsonObject
            {
                ["result"] = 1,
                ["player_count"] = playerCount,
            },
        }.ToJsonString();

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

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
