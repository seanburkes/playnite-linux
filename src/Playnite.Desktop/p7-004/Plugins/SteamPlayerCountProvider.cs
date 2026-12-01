using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Playnite.Core.Plugins;
using Playnite.Desktop.Shell;

namespace Playnite.Desktop.Plugins;

/// <summary>
/// Opt-in built-in provider for a bounded Steam current-player count. Requests only run while
/// the host-state setting is enabled, always target the public Steam endpoint, and report an
/// honest unavailable result instead of inventing a count.
/// </summary>
internal sealed class SteamPlayerCountProvider(
    HttpClient? httpClient = null,
    IPluginSettingsStore? settingsStore = null,
    TimeProvider? timeProvider = null,
    TimeSpan? requestTimeout = null,
    TimeSpan? cacheTtl = null,
    TimeSpan? errorBackoff = null)
    : IPlaynitePlugin, IGamePlayerCountProvider
{
    public const string PluginId = "playnite.builtin.steamplayers";
    public const string ProviderIdentifier = PluginId;
    public const string EnabledSettingKey = "fullscreen.online.steamplayers.enabled";
    public const string SteamPlayerCountEndpoint =
        "https://api.steampowered.com/ISteamUserStats/GetNumberOfCurrentPlayers/v1/";
    public const int MaxResponseBytes = 64 * 1024;
    internal const string AlgorithmVersion = "steamplayers.v1";

    private const int MaxCachedCounts = 128;
    private const int MaxBackoffEntries = 256;

    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DefaultErrorBackoff = TimeSpan.FromMinutes(1);

    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
    })
    {
        Timeout = TimeSpan.FromSeconds(6),
    };

    private readonly HttpClient client = httpClient ?? SharedClient;
    private readonly IPluginSettingsStore? store = settingsStore;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan timeout = requestTimeout ?? DefaultRequestTimeout;
    private readonly TimeSpan ttl = cacheTtl ?? DefaultCacheTtl;
    private readonly TimeSpan backoffDuration = errorBackoff ?? DefaultErrorBackoff;
    private readonly Lock cacheGate = new();
    private readonly Dictionary<string, CachedCount> cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> retryAfter = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Lazy<Task<CachedCount?>>> inflight = new(StringComparer.Ordinal);

    private PluginContext? hostContext;

    public PluginDescriptor Descriptor { get; } = new(
        PluginId,
        Guid.Empty,
        "Steam Player Count",
        new Version(1, 0, 0),
        PluginLoadKind.BuiltIn,
        PluginSurface.Core | PluginSurface.Desktop | PluginSurface.Fullscreen,
        PluginCapabilityKind.PlayerCounts,
        new PluginEntryPoints());

    public string ProviderId => ProviderIdentifier;

    public string DisplayName => "Steam";

    /// <summary>Reads the persisted opt-in flag; missing or malformed values default to off.</summary>
    internal static bool IsEnabled(IPluginSettingsStore? store) =>
        store is not null
        && FullscreenPreferences.ParseBoolean(
            store.Get(PluginHost.HostStatePluginId, EnabledSettingKey),
            fallback: false);

    public PluginRegistration Setup(PluginContext context)
    {
        hostContext = context ?? throw new ArgumentNullException(nameof(context));
        return new PluginRegistration { PlayerCountProviders = [this] };
    }

    public async Task<GamePlayerCountResult> GetPlayerCountAsync(
        GamePlayerCountRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!IsEnabled(store))
        {
            return GamePlayerCountResult.Unavailable(
                ProviderId, DisplayName, request.GameId, clock.GetUtcNow(),
                "Current player counts are off.");
        }

        if (!TryGetSteamAppId(request, out var appId))
        {
            return GamePlayerCountResult.Unavailable(
                ProviderId, DisplayName, request.GameId, clock.GetUtcNow(),
                "Current player counts are only available for Steam games.");
        }

        var key = BuildCacheKey(appId);
        var now = clock.GetUtcNow();

        if (!request.ForceRefresh && TryGetFresh(key, now, out var fresh))
        {
            return BuildResult(request.GameId, fresh, stale: false, error: null);
        }

        if (!request.ForceRefresh && IsBackedOff(key, now))
        {
            return TryBuildStale(request.GameId, key, "The current player count is temporarily unavailable.")
                ?? GamePlayerCountResult.Unavailable(
                    ProviderId, DisplayName, request.GameId, now,
                    "The current player count is temporarily unavailable.");
        }

        var lazy = GetOrAddInflight(key, appId, cancellationToken);
        CachedCount? count;
        try
        {
            count = await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (cacheGate)
            {
                if (inflight.TryGetValue(key, out var current) && ReferenceEquals(current, lazy))
                {
                    inflight.Remove(key);
                }
            }
        }

        if (count is not null)
        {
            return BuildResult(request.GameId, count, stale: false, error: null);
        }

        return TryBuildStale(request.GameId, key, "The current player count is unavailable right now.")
            ?? GamePlayerCountResult.Unavailable(
                ProviderId, DisplayName, request.GameId, now,
                "The current player count is unavailable right now.");
    }

    private GamePlayerCountResult BuildResult(
        Guid gameId,
        CachedCount count,
        bool stale,
        string? error) =>
        new(
            ProviderId,
            DisplayName,
            gameId,
            count.PlayerCount,
            count.ObservedAt,
            GamePlayerCountState.Available,
            stale,
            error);

    private GamePlayerCountResult? TryBuildStale(Guid gameId, string key, string error)
    {
        lock (cacheGate)
        {
            if (!cache.TryGetValue(key, out var cached))
            {
                return null;
            }

            return BuildResult(gameId, cached, stale: true, error);
        }
    }

    private Lazy<Task<CachedCount?>> GetOrAddInflight(
        string key,
        uint appId,
        CancellationToken cancellationToken)
    {
        lock (cacheGate)
        {
            if (inflight.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var created = new Lazy<Task<CachedCount?>>(
                () => FetchAsync(key, appId, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication);
            inflight[key] = created;
            return created;
        }
    }

    private bool TryGetFresh(string key, DateTimeOffset now, out CachedCount count)
    {
        lock (cacheGate)
        {
            if (cache.TryGetValue(key, out var cached))
            {
                var age = now - cached.ObservedAt;
                if (age < TimeSpan.Zero)
                {
                    age = TimeSpan.Zero;
                }

                if (age <= ttl)
                {
                    count = cached;
                    return true;
                }
            }
        }

        count = null!;
        return false;
    }

    private bool IsBackedOff(string key, DateTimeOffset now)
    {
        lock (cacheGate)
        {
            if (!retryAfter.TryGetValue(key, out var retryAt))
            {
                return false;
            }

            if (now < retryAt)
            {
                return true;
            }

            retryAfter.Remove(key);
            return false;
        }
    }

    private async Task<CachedCount?> FetchAsync(
        string key,
        uint appId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                timeoutCts.Token,
                cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildRequestUri(appId));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                RecordBackoff(key);
                return null;
            }

            if (response.Content.Headers.ContentLength is long contentLength && contentLength > MaxResponseBytes)
            {
                RecordBackoff(key);
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
            var bytes = await ReadBoundedBytesAsync(stream, MaxResponseBytes, linkedCts.Token).ConfigureAwait(false);
            if (bytes is null || !TryParseCount(bytes, clock.GetUtcNow(), out var count))
            {
                RecordBackoff(key);
                return null;
            }

            lock (cacheGate)
            {
                StoreCountLocked(key, count);
                retryAfter.Remove(key);
            }

            return count;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            RecordBackoff(key);
            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            RecordBackoff(key);
            hostContext?.Log($"Steam player count lookup failed for app {appId}: {exception.Message}");
            return null;
        }
    }

    private void RecordBackoff(string key)
    {
        lock (cacheGate)
        {
            var now = clock.GetUtcNow();
            retryAfter[key] = now + backoffDuration;
            if (retryAfter.Count > MaxBackoffEntries)
            {
                List<string>? expired = null;
                foreach (var pair in retryAfter)
                {
                    if (pair.Value <= now)
                    {
                        (expired ??= []).Add(pair.Key);
                    }
                }

                if (expired is not null)
                {
                    foreach (var expiredKey in expired)
                    {
                        retryAfter.Remove(expiredKey);
                    }
                }
            }
        }
    }

    private void StoreCountLocked(string key, CachedCount count)
    {
        cache[key] = count;
        if (cache.Count <= MaxCachedCounts)
        {
            return;
        }

        var oldestKey = default(string);
        var oldest = DateTimeOffset.MaxValue;
        foreach (var pair in cache)
        {
            if (pair.Value.ObservedAt < oldest)
            {
                oldest = pair.Value.ObservedAt;
                oldestKey = pair.Key;
            }
        }

        if (oldestKey is not null)
        {
            cache.Remove(oldestKey);
        }
    }

    internal static Uri BuildRequestUri(uint appId) =>
        new(
            $"{SteamPlayerCountEndpoint}?appid={appId.ToString(CultureInfo.InvariantCulture)}&format=json",
            UriKind.Absolute);

    internal static string BuildCacheKey(uint appId) =>
        $"{ProviderIdentifier}|{appId.ToString(CultureInfo.InvariantCulture)}|{AlgorithmVersion}";

    private static bool TryGetSteamAppId(GamePlayerCountRequest request, out uint appId)
    {
        appId = 0;
        if (request.SourcePluginId != StoreCatalog.SteamPluginId
            || string.IsNullOrWhiteSpace(request.StoreGameId)
            || request.StoreGameId.Length > 20)
        {
            return false;
        }

        return uint.TryParse(
            request.StoreGameId.Trim(),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out appId)
            && appId > 0;
    }

    private static bool TryParseCount(byte[] utf8Bytes, DateTimeOffset observedAt, out CachedCount count)
    {
        count = null!;
        try
        {
            using var document = JsonDocument.Parse(utf8Bytes, new JsonDocumentOptions
            {
                MaxDepth = 8,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });

            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("response", out var response)
                || response.ValueKind != JsonValueKind.Object
                || !response.TryGetProperty("result", out var result)
                || result.ValueKind != JsonValueKind.Number
                || !result.TryGetInt32(out var status)
                || status != 1
                || !response.TryGetProperty("player_count", out var players)
                || players.ValueKind != JsonValueKind.Number
                || !players.TryGetInt64(out var playerCount)
                || playerCount < 0
                || playerCount > int.MaxValue)
            {
                return false;
            }

            count = new CachedCount((int)playerCount, observedAt);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        var chunk = new byte[4096];
        var total = 0;
        while (true)
        {
            var read = await stream
                .ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, (maxBytes + 1) - total)), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            memory.Write(chunk, 0, read);
        }

        return StripUtf8Bom(memory.ToArray());
    }

    private static byte[] StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes[3..]
            : bytes;

    private sealed record CachedCount(int PlayerCount, DateTimeOffset ObservedAt);
}
