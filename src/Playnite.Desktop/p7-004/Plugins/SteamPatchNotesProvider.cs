using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Playnite.Core.Plugins;
using Playnite.Desktop.Shell;

namespace Playnite.Desktop.Plugins;

/// <summary>
/// Opt-in built-in provider for bounded Steam patch notes. Requests only run while the
/// host-state setting is enabled, always target the public Steam news endpoint, and return
/// sanitized plain text with an honest stale or unavailable state.
/// </summary>
internal sealed class SteamPatchNotesProvider(
    HttpClient? httpClient = null,
    IPluginSettingsStore? settingsStore = null,
    TimeProvider? timeProvider = null,
    TimeSpan? requestTimeout = null,
    TimeSpan? cacheTtl = null,
    TimeSpan? errorBackoff = null)
    : IPlaynitePlugin, IGameSupplementProvider
{
    public const string PluginId = "playnite.builtin.steamnews";
    public const string ProviderIdentifier = PluginId;
    public const string EnabledSettingKey = "fullscreen.online.steamnews.enabled";
    public const string SteamNewsEndpoint = "https://api.steampowered.com/ISteamNews/GetNewsForApp/v2/";
    public const int MaxItems = GameSupplementLimits.MaxItems;
    public const int DisplayedItems = GameSupplementLimits.DisplayedItems;
    public const int MaxResponseBytes = 256 * 1024;
    public const int MaxTitleLength = GameSupplementLimits.MaxTitleLength;
    public const int MaxSummaryLength = GameSupplementLimits.MaxSummaryLength;
    internal const string AlgorithmVersion = "steamnews.v2";

    private const int MaxCachedFeeds = 128;
    private const int MaxBackoffEntries = 256;
    private const int MaxSourceUrlLength = 2048;

    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DefaultErrorBackoff = TimeSpan.FromMinutes(5);

    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
    })
    {
        Timeout = TimeSpan.FromSeconds(6),
    };

    private static readonly HashSet<string> SteamLanguages = new(StringComparer.Ordinal)
    {
        "english", "german", "french", "italian", "spanish", "portuguese", "brazilian",
        "russian", "japanese", "korean", "schinese", "tchinese", "polish", "turkish",
        "thai", "ukrainian", "czech", "danish", "dutch", "finnish", "greek", "hungarian",
        "norwegian", "romanian", "swedish", "bulgarian", "vietnamese", "indonesian",
    };

    private readonly HttpClient client = httpClient ?? SharedClient;
    private readonly IPluginSettingsStore? store = settingsStore;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan timeout = requestTimeout ?? DefaultRequestTimeout;
    private readonly TimeSpan ttl = cacheTtl ?? DefaultCacheTtl;
    private readonly TimeSpan backoffDuration = errorBackoff ?? DefaultErrorBackoff;
    private readonly Lock cacheGate = new();
    private readonly Dictionary<string, CachedFeed> cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> retryAfter = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Lazy<Task<CachedFeed?>>> inflight = new(StringComparer.Ordinal);

    private PluginContext? hostContext;

    public PluginDescriptor Descriptor { get; } = new(
        PluginId,
        Guid.Empty,
        "Steam Patch Notes",
        new Version(1, 0, 0),
        PluginLoadKind.BuiltIn,
        PluginSurface.Core | PluginSurface.Desktop | PluginSurface.Fullscreen,
        PluginCapabilityKind.Supplements,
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
        return new PluginRegistration { SupplementProviders = [this] };
    }

    public async Task<GameSupplementResult> GetSupplementAsync(
        GameSupplementRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!IsEnabled(store))
        {
            return GameSupplementResult.Unavailable(
                ProviderId, DisplayName, request.GameId, clock.GetUtcNow(), "Online patch notes are off.");
        }

        if (!TryGetSteamAppId(request, out var appId))
        {
            return GameSupplementResult.Unavailable(
                ProviderId, DisplayName, request.GameId, clock.GetUtcNow(),
                "Patch notes are only available for Steam games.");
        }

        var locale = NormalizeLocale(request.Locale);
        var key = BuildCacheKey(appId, locale);
        var now = clock.GetUtcNow();

        if (!request.ForceRefresh && TryGetFresh(key, now, out var fresh))
        {
            return BuildResult(request.GameId, fresh, stale: false, error: null);
        }

        if (!request.ForceRefresh && IsBackedOff(key, now))
        {
            return TryBuildStale(request.GameId, key, now, "Patch notes are temporarily unavailable.")
                ?? GameSupplementResult.Unavailable(
                    ProviderId, DisplayName, request.GameId, now, "Patch notes are temporarily unavailable.");
        }

        var lazy = GetOrAddInflight(key, appId, locale, cancellationToken);
        CachedFeed? feed;
        try
        {
            feed = await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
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

        if (feed is not null)
        {
            return BuildResult(request.GameId, feed, stale: false, error: null);
        }

        return TryBuildStale(request.GameId, key, now, "Patch notes are unavailable right now.")
            ?? GameSupplementResult.Unavailable(
                ProviderId, DisplayName, request.GameId, now, "Patch notes are unavailable right now.");
    }

    private GameSupplementResult BuildResult(
        Guid gameId,
        CachedFeed feed,
        bool stale,
        string? error) =>
        new(
            ProviderId,
            DisplayName,
            gameId,
            feed.Items,
            feed.ObservedAt,
            feed.Items.Count == 0 ? GameSupplementState.Empty : GameSupplementState.Available,
            stale,
            feed.SourceUrl,
            error);

    private GameSupplementResult? TryBuildStale(Guid gameId, string key, DateTimeOffset now, string error)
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

    private Lazy<Task<CachedFeed?>> GetOrAddInflight(
        string key,
        uint appId,
        string locale,
        CancellationToken cancellationToken)
    {
        lock (cacheGate)
        {
            if (inflight.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var created = new Lazy<Task<CachedFeed?>>(
                () => FetchAsync(key, appId, locale, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication);
            inflight[key] = created;
            return created;
        }
    }

    private bool TryGetFresh(string key, DateTimeOffset now, out CachedFeed feed)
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
                    feed = cached;
                    return true;
                }
            }
        }

        feed = null!;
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

    private async Task<CachedFeed?> FetchAsync(
        string key,
        uint appId,
        string locale,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                timeoutCts.Token,
                cancellationToken);
            var requestUri = BuildRequestUri(appId, locale);
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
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
            if (bytes is null || !TryParseFeed(bytes, appId, clock.GetUtcNow(), locale, out var feed))
            {
                RecordBackoff(key);
                return null;
            }

            lock (cacheGate)
            {
                StoreFeedLocked(key, feed);
                retryAfter.Remove(key);
            }

            return feed;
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
            hostContext?.Log($"Steam patch notes lookup failed for app {appId}: {exception.Message}");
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

    private void StoreFeedLocked(string key, CachedFeed feed)
    {
        cache[key] = feed;
        if (cache.Count <= MaxCachedFeeds)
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

    internal static Uri BuildRequestUri(uint appId, string locale)
    {
        var language = NormalizeLocale(locale);
        return new Uri(
            $"{SteamNewsEndpoint}?appid={appId.ToString(CultureInfo.InvariantCulture)}" +
            $"&count={MaxItems.ToString(CultureInfo.InvariantCulture)}" +
            $"&maxlength={MaxSummaryLength.ToString(CultureInfo.InvariantCulture)}" +
            $"&format=json&l={Uri.EscapeDataString(language)}",
            UriKind.Absolute);
    }

    internal static string BuildCacheKey(uint appId, string locale) =>
        $"{ProviderIdentifier}|{appId.ToString(CultureInfo.InvariantCulture)}|{NormalizeLocale(locale)}|{AlgorithmVersion}";

    internal static string NormalizeLocale(string? raw)
    {
        var value = raw?.Trim().ToLowerInvariant();
        return value switch
        {
            null or "" => "english",
            "en" => "english",
            "de" => "german",
            "fr" => "french",
            "it" => "italian",
            "es" => "spanish",
            "pt" => "portuguese",
            "pt-br" or "pt_br" => "brazilian",
            "ru" => "russian",
            "ja" => "japanese",
            "ko" => "korean",
            "zh" or "zh-cn" or "zh_cn" => "schinese",
            "zh-tw" or "zh_tw" => "tchinese",
            "pl" => "polish",
            "tr" => "turkish",
            "th" => "thai",
            "uk" => "ukrainian",
            "cs" => "czech",
            "da" => "danish",
            "nl" => "dutch",
            "fi" => "finnish",
            "el" => "greek",
            "hu" => "hungarian",
            "no" => "norwegian",
            "ro" => "romanian",
            "sv" => "swedish",
            "bg" => "bulgarian",
            "vi" => "vietnamese",
            "id" => "indonesian",
            _ => value is not null && SteamLanguages.Contains(value) ? value : "english",
        };
    }

    private static bool TryGetSteamAppId(GameSupplementRequest request, out uint appId)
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

    private static bool TryParseFeed(
        byte[] utf8Bytes,
        uint requestedAppId,
        DateTimeOffset observedAt,
        string locale,
        out CachedFeed feed)
    {
        feed = null!;
        try
        {
            using var document = JsonDocument.Parse(utf8Bytes, new JsonDocumentOptions
            {
                MaxDepth = 16,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });

            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("appnews", out var appNews)
                || appNews.ValueKind != JsonValueKind.Object
                || !appNews.TryGetProperty("appid", out var appIdElement)
                || appIdElement.ValueKind != JsonValueKind.Number
                || !appIdElement.TryGetUInt32(out var returnedAppId)
                || returnedAppId != requestedAppId
                || !appNews.TryGetProperty("newsitems", out var newsItems)
                || newsItems.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var now = observedAt;
            var items = new List<PluginSupplementItem>(Math.Min(newsItems.GetArrayLength(), MaxItems));
            string? sourceUrl = null;
            foreach (var item in newsItems.EnumerateArray())
            {
                if (items.Count >= MaxItems)
                {
                    break;
                }

                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var title = Sanitize(ReadString(item, "title"), MaxTitleLength);
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                if (!TryReadPublishedAt(item, out var publishedAt))
                {
                    continue;
                }

                var summary = Sanitize(ReadString(item, "contents"), MaxSummaryLength);
                var url = NormalizeSourceUrl(ReadString(item, "url"));
                var id = Sanitize(ReadString(item, "gid"), 64);
                if (string.IsNullOrWhiteSpace(id))
                {
                    id = $"{locale}-{publishedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}-{items.Count}";
                }

                items.Add(new PluginSupplementItem(id, title, summary, publishedAt, url));
                sourceUrl ??= url;
            }

            items.Sort(static (left, right) => right.PublishedAt.CompareTo(left.PublishedAt));
            feed = new CachedFeed(items, now, sourceUrl);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadPublishedAt(JsonElement item, out DateTimeOffset publishedAt)
    {
        publishedAt = default;
        if (item.TryGetProperty("date", out var date)
            && date.ValueKind == JsonValueKind.Number
            && date.TryGetInt64(out var seconds)
            && seconds is > 0 and < 253402300800)
        {
            publishedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return true;
        }

        return false;
    }

    private static string? ReadString(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Sanitize(string? raw, int maxLength) =>
        DescriptionTextFormatter.Format(raw, maxLength);

    internal static string? NormalizeSourceUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxSourceUrlLength)
        {
            return null;
        }

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return IsAllowedSteamHost(uri.Host) ? uri.AbsoluteUri : null;
    }

    private static bool IsAllowedSteamHost(string host) =>
        host.Equals("steampowered.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".steampowered.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".steamcommunity.com", StringComparison.OrdinalIgnoreCase);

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

    private sealed record CachedFeed(
        IReadOnlyList<PluginSupplementItem> Items,
        DateTimeOffset ObservedAt,
        string? SourceUrl);
}
