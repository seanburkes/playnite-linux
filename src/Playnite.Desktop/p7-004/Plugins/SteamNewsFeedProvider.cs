using System.Globalization;
using System.Net.Http;
using System.Xml;
using System.Xml.Linq;
using Playnite.Core.Plugins;
using Playnite.Desktop.Shell;

namespace Playnite.Desktop.Plugins;

/// <summary>
/// Opt-in built-in provider for the fullscreen News view. It reads exactly one fixed,
/// host-configured feed — <see cref="SteamNewsFeedEndpoint"/> — and never accepts a
/// user-supplied URL, which would require SSRF and redirect controls.
///
/// Endpoint choice: https://store.steampowered.com/feeds/news.xml is Steam's public,
/// stable RSS 1.0/RDF feed. It answers over HTTPS, is modest in size (~64 KiB), ships a
/// Last-Modified validator for conditional requests, and carries title, link, date and a
/// markup summary for each item. It is used as an all-Steam gaming-news feed rather than a
/// per-game feed, so the view needs no selected game and no library query. Requests only run
/// while <see cref="EnabledSettingKey"/> is enabled, always target the constant endpoint,
/// and return sanitized plain text with an honest stale or unavailable state.
/// </summary>
internal sealed class SteamNewsFeedProvider(
    HttpClient? httpClient = null,
    IPluginSettingsStore? settingsStore = null,
    TimeProvider? timeProvider = null,
    TimeSpan? requestTimeout = null,
    TimeSpan? cacheTtl = null,
    TimeSpan? errorBackoff = null)
    : IPlaynitePlugin, INewsFeedProvider
{
    public const string PluginId = "playnite.builtin.newsfeed";
    public const string ProviderIdentifier = PluginId;
    public const string EnabledSettingKey = "fullscreen.online.news.enabled";
    public const string SteamNewsFeedEndpoint = "https://store.steampowered.com/feeds/news.xml";
    public const int MaxResponseBytes = 1024 * 1024;
    public const int MaxXmlDepth = 32;
    public const int MaxParsedItems = 100;
    internal const string AlgorithmVersion = "steamnewsfeed.v1";

    private const int MaxLinkLength = 2048;
    private const int MaxIdLength = 128;
    private const int MaxBackoffEntries = 64;

    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DefaultErrorBackoff = TimeSpan.FromMinutes(2);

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
    private readonly Dictionary<string, CachedFeed> cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> retryAfter = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Lazy<Task<CachedFeed?>>> inflight = new(StringComparer.Ordinal);

    private PluginContext? hostContext;

    public PluginDescriptor Descriptor { get; } = new(
        PluginId,
        Guid.Empty,
        "Steam News",
        new Version(1, 0, 0),
        PluginLoadKind.BuiltIn,
        PluginSurface.Core | PluginSurface.Desktop | PluginSurface.Fullscreen,
        PluginCapabilityKind.NewsFeeds,
        new PluginEntryPoints());

    public string ProviderId => ProviderIdentifier;

    public string DisplayName => "Steam News";

    /// <summary>Reads the persisted opt-in flag; missing or malformed values default to off.</summary>
    internal static bool IsEnabled(IPluginSettingsStore? store) =>
        store is not null
        && FullscreenPreferences.ParseBoolean(
            store.Get(PluginHost.HostStatePluginId, EnabledSettingKey),
            fallback: false);

    public PluginRegistration Setup(PluginContext context)
    {
        hostContext = context ?? throw new ArgumentNullException(nameof(context));
        return new PluginRegistration { NewsFeedProviders = [this] };
    }

    public async Task<NewsFeedSnapshot> GetNewsAsync(
        NewsFeedRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = clock.GetUtcNow();
        if (!IsEnabled(store))
        {
            return NewsFeedSnapshot.Unavailable(
                ProviderId, DisplayName, now, "Online news is off.");
        }

        var key = BuildCacheKey();
        if (!request.ForceRefresh && TryGetFresh(key, now, out var fresh))
        {
            return BuildResult(fresh, stale: false, error: null);
        }

        if (!request.ForceRefresh && IsBackedOff(key, now))
        {
            return TryBuildStale(key, "News is temporarily unavailable.")
                ?? NewsFeedSnapshot.Unavailable(
                    ProviderId, DisplayName, now, "News is temporarily unavailable.");
        }

        var lazy = GetOrAddInflight(key);
        var feed = await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (feed is not null)
        {
            return BuildResult(feed, stale: false, error: null);
        }

        return TryBuildStale(key, "News is unavailable right now.")
            ?? NewsFeedSnapshot.Unavailable(
                ProviderId, DisplayName, now, "News is unavailable right now.");
    }

    private NewsFeedSnapshot BuildResult(CachedFeed feed, bool stale, string? error) =>
        new(
            ProviderId,
            DisplayName,
            feed.Items,
            feed.ObservedAt,
            feed.Items.Count == 0 ? NewsFeedState.Empty : NewsFeedState.Available,
            stale,
            error);

    private NewsFeedSnapshot? TryBuildStale(string key, string error)
    {
        lock (cacheGate)
        {
            return cache.TryGetValue(key, out var cached)
                ? BuildResult(cached, stale: true, error)
                : null;
        }
    }

    private Lazy<Task<CachedFeed?>> GetOrAddInflight(string key)
    {
        Lazy<Task<CachedFeed?>> created;
        lock (cacheGate)
        {
            if (inflight.TryGetValue(key, out var existing))
            {
                return existing;
            }

            created = new Lazy<Task<CachedFeed?>>(
                () => FetchAsync(key),
                LazyThreadSafetyMode.ExecutionAndPublication);
            inflight[key] = created;
        }

        // The shared fetch outlives its first waiter: drop the in-flight entry only when the
        // shared task completes so a cancelled caller cannot start a duplicate request.
        _ = created.Value.ContinueWith(
            _ =>
            {
                lock (cacheGate)
                {
                    if (inflight.TryGetValue(key, out var current) && ReferenceEquals(current, created))
                    {
                        inflight.Remove(key);
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return created;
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

    private async Task<CachedFeed?> FetchAsync(string key)
    {
        CachedFeed? cached;
        lock (cacheGate)
        {
            cache.TryGetValue(key, out cached);
        }

        try
        {
            using var timeoutCts = new CancellationTokenSource(timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildRequestUri());
            request.Headers.Accept.ParseAdd(
                "application/rss+xml, application/atom+xml, application/xml;q=0.9, text/xml;q=0.8");
            request.Headers.TryAddWithoutValidation(
                "User-Agent", "PlayniteLinuxFullscreenNews/1.0 (+https://github.com/seanburkes/playnite-linux)");
            if (cached?.ETag is { Length: > 0 } etag)
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            if (cached?.LastModified is { } lastModified)
            {
                request.Headers.IfModifiedSince = lastModified;
            }

            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
            {
                if (cached is null)
                {
                    RecordBackoff(key);
                    return null;
                }

                // A not-modified answer confirms the cached copy now without re-reading a body.
                var confirmed = cached with
                {
                    ObservedAt = clock.GetUtcNow(),
                    ETag = response.Headers.ETag?.ToString() ?? cached.ETag,
                    LastModified = response.Content.Headers.LastModified ?? cached.LastModified,
                };
                lock (cacheGate)
                {
                    cache[key] = confirmed;
                    retryAfter.Remove(key);
                }

                return confirmed;
            }

            if (!response.IsSuccessStatusCode)
            {
                RecordBackoff(key);
                return null;
            }

            if (response.Content.Headers.ContentLength is long contentLength
                && contentLength > MaxResponseBytes)
            {
                RecordBackoff(key);
                return null;
            }

            await using var stream = await response.Content
                .ReadAsStreamAsync(timeoutCts.Token)
                .ConfigureAwait(false);
            var bytes = await ReadBoundedBytesAsync(stream, MaxResponseBytes, timeoutCts.Token)
                .ConfigureAwait(false);
            if (bytes is null || !TryParseFeed(bytes, out var items))
            {
                RecordBackoff(key);
                return null;
            }

            var feed = new CachedFeed(
                items,
                clock.GetUtcNow(),
                response.Headers.ETag?.ToString(),
                response.Content.Headers.LastModified);
            lock (cacheGate)
            {
                StoreFeedLocked(key, feed);
                retryAfter.Remove(key);
            }

            return feed;
        }
        catch (OperationCanceledException)
        {
            RecordBackoff(key);
            return null;
        }
        catch (Exception exception)
        {
            RecordBackoff(key);
            hostContext?.Log($"Steam news feed lookup failed: {exception.Message}");
            return null;
        }
    }

    private void RecordBackoff(string key)
    {
        lock (cacheGate)
        {
            var now = clock.GetUtcNow();
            retryAfter[key] = now + backoffDuration;
            if (retryAfter.Count <= MaxBackoffEntries)
            {
                return;
            }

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

    private void StoreFeedLocked(string key, CachedFeed feed) => cache[key] = feed;

    internal static Uri BuildRequestUri() => new(SteamNewsFeedEndpoint, UriKind.Absolute);

    internal static string BuildCacheKey() => $"{ProviderIdentifier}|{AlgorithmVersion}";

    /// <summary>Validates a feed link as an absolute HTTPS URL safe to hand to the browser.</summary>
    internal static string? NormalizeLink(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || raw.Length > MaxLinkLength
            || raw.Any(char.IsControl))
        {
            return null;
        }

        return Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort
            && uri.UserInfo.Length == 0
            && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.AbsoluteUri
            : null;
    }

    private bool TryParseFeed(byte[] utf8Bytes, out IReadOnlyList<NewsFeedItem> items)
    {
        items = [];
        try
        {
            var settings = new XmlReaderSettings
            {
                // No DTDs, no external resolution and no entity expansion are ever reachable.
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxResponseBytes,
                MaxCharactersFromEntities = 1024,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true,
                CheckCharacters = true,
                CloseInput = true,
            };

            // Enforce the depth cap while reading, before the tree is materialised.
            using (var depthStream = new MemoryStream(utf8Bytes, writable: false))
            using (var depthReader = XmlReader.Create(depthStream, settings))
            {
                while (depthReader.Read())
                {
                    if (depthReader.Depth > MaxXmlDepth)
                    {
                        return false;
                    }
                }
            }

            using var stream = new MemoryStream(utf8Bytes, writable: false);
            using var reader = XmlReader.Create(stream, settings);
            var document = XDocument.Load(reader, LoadOptions.None);
            var root = document.Root;
            if (root is null
                || !TryEnforceDepth(root, MaxXmlDepth)
                || !TryClassify(root, out var kind))
            {
                return false;
            }

            var parsed = new List<NewsFeedItem>(NewsFeedLimits.MaxItems);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var ordinal = 0;
            foreach (var element in ItemElements(root, kind))
            {
                if (ordinal++ >= MaxParsedItems)
                {
                    break;
                }

                // A single malformed or incomplete item is isolated and skipped; the rest of
                // the feed still renders.
                try
                {
                    if (TryParseItem(element, kind, ordinal, out var item)
                        && seenIds.Add(item.Id))
                    {
                        parsed.Add(item);
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    hostContext?.Log($"Skipped a malformed news item ({exception.GetType().Name}).");
                }
            }

            parsed.Sort(static (left, right) => right.PublishedAt.CompareTo(left.PublishedAt));
            items = parsed.Take(NewsFeedLimits.MaxItems).ToArray();
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            hostContext?.Log($"Rejected a malformed news feed ({exception.GetType().Name}).");
            return false;
        }
    }

    private static bool TryClassify(XElement root, out FeedKind kind)
    {
        kind = root.Name.LocalName switch
        {
            "feed" => FeedKind.Atom,
            "rss" => FeedKind.Rss2,
            "RDF" => FeedKind.Rss1,
            _ => FeedKind.Unknown,
        };
        return kind != FeedKind.Unknown;
    }

    private static IEnumerable<XElement> ItemElements(XElement root, FeedKind kind) => kind switch
    {
        FeedKind.Atom => root.Elements().Where(element => element.Name.LocalName == "entry"),
        FeedKind.Rss1 => root.Elements().Where(element => element.Name.LocalName == "item"),
        FeedKind.Rss2 => root.Elements()
            .Where(element => element.Name.LocalName == "channel")
            .SelectMany(channel => channel.Elements().Where(element => element.Name.LocalName == "item")),
        _ => [],
    };

    private static bool TryEnforceDepth(XElement root, int maxDepth)
    {
        var pending = new Stack<(XElement Element, int Depth)>();
        pending.Push((root, 1));
        while (pending.Count > 0)
        {
            var (element, depth) = pending.Pop();
            if (depth > maxDepth)
            {
                return false;
            }

            foreach (var child in element.Elements())
            {
                pending.Push((child, depth + 1));
            }
        }

        return true;
    }

    private static bool TryParseItem(XElement element, FeedKind kind, int ordinal, out NewsFeedItem item)
    {
        item = null!;

        var title = Sanitize(ChildText(element, "title"), NewsFeedLimits.MaxTitleLength);
        if (title.Length == 0)
        {
            return false;
        }

        var link = NormalizeLink(kind == FeedKind.Atom ? AtomLink(element) : ChildText(element, "link"))
            ?? NormalizeLink(ChildText(element, "guid"))
            ?? NormalizeLink(ChildText(element, "id"));
        if (link is null)
        {
            return false;
        }

        if (!TryReadPublishedAt(element, kind, out var publishedAt))
        {
            return false;
        }

        var summary = Sanitize(
            FirstNonEmpty(
                ChildText(element, "encoded"),
                ChildText(element, "description"),
                ChildText(element, "summary"),
                ChildText(element, "content")),
            NewsFeedLimits.MaxSummaryLength);
        var source = Sanitize(
            FirstNonEmpty(
                ChildText(element, "author"),
                ChildText(element, "creator"),
                ChildText(element, "category")),
            NewsFeedLimits.MaxSourceLength);
        if (source.Length == 0)
        {
            source = "Steam";
        }

        var id = Sanitize(FirstNonEmpty(ChildText(element, "guid"), ChildText(element, "id")), MaxIdLength);
        if (id.Length == 0)
        {
            id = $"{publishedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}-{ordinal.ToString(CultureInfo.InvariantCulture)}";
        }

        item = new NewsFeedItem(id, title, source, publishedAt, summary, link);
        return true;
    }

    private static string? AtomLink(XElement element)
    {
        var links = element.Elements().Where(child => child.Name.LocalName == "link").ToArray();
        var alternate = links.FirstOrDefault(link =>
            string.Equals((string?)link.Attribute("rel"), "alternate", StringComparison.OrdinalIgnoreCase))
            ?? links.FirstOrDefault(link => link.Attribute("rel") is null);
        return alternate is null
            ? (links.FirstOrDefault()?.Attribute("href")?.Value ?? ChildText(element, "link"))
            : alternate.Attribute("href")?.Value;
    }

    private static bool TryReadPublishedAt(XElement element, FeedKind kind, out DateTimeOffset publishedAt)
    {
        var raw = kind == FeedKind.Atom
            ? FirstNonEmpty(ChildText(element, "published"), ChildText(element, "updated"))
            : FirstNonEmpty(
                ChildText(element, "pubDate"),
                ChildText(element, "date"),
                ChildText(element, "published"),
                ChildText(element, "updated"));
        return TryParseDate(raw, out publishedAt);
    }

    internal static bool TryParseDate(string? raw, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 64)
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                raw.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal,
                out var parsed)
            || parsed.Year is < 1990 or > 2100)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    private static string? ChildText(XElement element, string localName) =>
        element.Elements()
            .FirstOrDefault(child => child.Name.LocalName == localName)
            ?.Value;

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private static string Sanitize(string? raw, int maxLength) =>
        DescriptionTextFormatter.Format(raw, maxLength).Trim();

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

    private enum FeedKind
    {
        Unknown = 0,
        Rss2 = 1,
        Rss1 = 2,
        Atom = 3,
    }

    private sealed record CachedFeed(
        IReadOnlyList<NewsFeedItem> Items,
        DateTimeOffset ObservedAt,
        string? ETag,
        DateTimeOffset? LastModified);
}
