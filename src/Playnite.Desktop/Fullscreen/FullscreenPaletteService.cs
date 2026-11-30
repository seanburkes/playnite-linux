using System.Diagnostics;
using System.Globalization;
using Avalonia.Media;
using Playnite.Desktop.Shell;

namespace Playnite.Desktop.Fullscreen;

/// <summary>The small semantic colour set derived from one validated artwork asset.</summary>
internal sealed record FullscreenPalette(Color Accent, Color OnAccent, Color Scrim);

/// <summary>
/// Computes bounded artwork accents off the UI thread and keeps an in-memory palette cache
/// keyed by the artwork revision, thumbnail bucket and algorithm version.
/// </summary>
internal sealed class FullscreenPaletteService : IDisposable
{
    internal const int AlgorithmVersion = 1;
    internal const int ThumbnailLongestEdge = 128;
    internal const int MaxCacheEntries = 512;
    internal const long MaxCacheBytes = 256 * 1024;
    internal const double MinimumContrastOnAccent = 4.5;
    internal const double MinimumContrastOnBackdrop = 3.0;
    internal const int MaxScrimAlpha = 0x40;
    internal const int MinimumChromaticPixelPercent = 1;

    private static readonly Color DefaultBackdrop = Color.FromRgb(0x10, 0x18, 0x2C);

    private readonly LibraryArtworkLoader loader;
    private readonly Func<ArtworkAsset, CancellationToken, Task<PaletteThumbnail?>> thumbnailLoader;
    private readonly int maxCacheEntries;
    private readonly long maxCacheBytes;
    private readonly SemaphoreSlim paletteWorker = new(1, 1);
    private readonly object cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> cacheIndex = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> cacheLru = new();

    private long cachedBytes;
    private long lastRequestMilliseconds;
    private int computationCount;
    private volatile bool disposed;

    internal FullscreenPaletteService(
        LibraryArtworkLoader loader,
        Func<ArtworkAsset, CancellationToken, Task<PaletteThumbnail?>>? thumbnailLoader = null,
        int maxCacheEntries = MaxCacheEntries,
        long maxCacheBytes = MaxCacheBytes)
    {
        ArgumentNullException.ThrowIfNull(loader);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCacheEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCacheBytes);
        this.loader = loader;
        this.thumbnailLoader = thumbnailLoader ?? LoadThumbnailAsync;
        this.maxCacheEntries = maxCacheEntries;
        this.maxCacheBytes = maxCacheBytes;
    }

    internal int CachedEntryCount
    {
        get
        {
            lock (cacheLock)
            {
                return cacheIndex.Count;
            }
        }
    }

    internal long CachedBytes
    {
        get
        {
            lock (cacheLock)
            {
                return cachedBytes;
            }
        }
    }

    /// <summary>Gets how many palettes have actually been computed rather than served from cache.</summary>
    internal int ComputationCount => Volatile.Read(ref computationCount);

    /// <summary>Gets the duration of the most recent resolved request, including worker wait.</summary>
    internal long LastRequestMilliseconds => Interlocked.Read(ref lastRequestMilliseconds);

    /// <summary>
    /// Resolves the selected game's local background, then cover, and computes an accent on a
    /// worker. Returns <see langword="null"/> when the game has no usable artwork.
    /// </summary>
    public Task<FullscreenPalette?> GetAsync(LibraryRow? row, CancellationToken cancellationToken)
    {
        if (row is null || disposed)
        {
            return Task.FromResult<FullscreenPalette?>(null);
        }

        return Task.Run(() => GetCoreAsync(row, cancellationToken), cancellationToken);
    }

    private Task<PaletteThumbnail?> LoadThumbnailAsync(ArtworkAsset asset, CancellationToken cancellationToken) =>
        loader.LoadPaletteThumbnailAsync(asset, ThumbnailLongestEdge, cancellationToken);

    internal static string BuildCacheKey(string artworkKey) =>
        string.Create(CultureInfo.InvariantCulture,
            $"palette-v{AlgorithmVersion}|{ThumbnailLongestEdge}|{artworkKey}");

    private async Task<FullscreenPalette?> GetCoreAsync(LibraryRow row, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = loader.ResolveArtworkAsset(row, ArtworkSlot.Hero)
                ?? loader.ResolveArtworkAsset(row, ArtworkSlot.Cover);
            if (asset is null)
            {
                return null;
            }

            var key = BuildCacheKey(asset.Key);
            if (TryGetCached(key, out var cached))
            {
                return cached;
            }

            await paletteWorker.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryGetCached(key, out cached))
                {
                    return cached;
                }

                var thumbnail = await thumbnailLoader(asset, cancellationToken).ConfigureAwait(false);
                if (thumbnail is null)
                {
                    return null;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!loader.IsArtworkAssetCurrent(asset))
                {
                    return null;
                }

                var palette = ComputePalette(thumbnail, DefaultBackdrop);
                if (palette is null)
                {
                    return null;
                }

                cancellationToken.ThrowIfCancellationRequested();
                Interlocked.Increment(ref computationCount);
                Store(key, palette);
                return palette;
            }
            finally
            {
                paletteWorker.Release();
            }
        }
        finally
        {
            Interlocked.Exchange(ref lastRequestMilliseconds,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    internal static FullscreenPalette? ComputePalette(PaletteThumbnail thumbnail, Color? backdrop = null)
    {
        ArgumentNullException.ThrowIfNull(thumbnail);
        return ComputePalette(thumbnail.Bgra, thumbnail.Width, thumbnail.Height, thumbnail.Stride,
            backdrop ?? DefaultBackdrop);
    }

    /// <summary>
    /// Deterministically picks the strongest chromatic hue bucket, clamps it for visibility over
    /// the dark scrim, and selects an accessible foreground. Returns null for untinted artwork.
    /// </summary>
    internal static FullscreenPalette? ComputePalette(
        ReadOnlySpan<byte> bgra, int width, int height, int stride, Color backdrop)
    {
        if (width <= 0 || height <= 0 || stride < width * 4 || bgra.Length < stride * height)
        {
            return null;
        }

        const int bucketCount = 12;
        var weights = new double[bucketCount];
        var sumR = new double[bucketCount];
        var sumG = new double[bucketCount];
        var sumB = new double[bucketCount];
        var sampled = 0;
        var chromatic = 0;

        for (var y = 0; y < height; y++)
        {
            var rowStart = y * stride;
            for (var x = 0; x < width; x++)
            {
                var pixel = rowStart + (x * 4);
                var b = bgra[pixel];
                var g = bgra[pixel + 1];
                var r = bgra[pixel + 2];
                var a = bgra[pixel + 3];
                if (a < 128)
                {
                    continue;
                }

                sampled++;
                var max = Math.Max(r, Math.Max(g, b));
                var min = Math.Min(r, Math.Min(g, b));
                if (max < 24)
                {
                    continue;
                }

                var delta = max - min;
                var saturation = max == 0 ? 0 : delta / (double)max;
                if (saturation < 0.18)
                {
                    continue;
                }

                var value = max / 255d;
                var hue = Hue(r, g, b, max, delta);
                var bucket = (int)(hue / 30d) % bucketCount;
                var weight = saturation * (0.35 + (0.65 * value));
                weights[bucket] += weight;
                sumR[bucket] += r * weight;
                sumG[bucket] += g * weight;
                sumB[bucket] += b * weight;
                chromatic++;
            }
        }

        var minimumChromatic = Math.Max(4,
            (int)Math.Ceiling(sampled * MinimumChromaticPixelPercent / 100d));
        if (sampled == 0 || chromatic < minimumChromatic)
        {
            return null;
        }

        var best = -1;
        var bestWeight = 0d;
        for (var index = 0; index < bucketCount; index++)
        {
            if (weights[index] > bestWeight)
            {
                bestWeight = weights[index];
                best = index;
            }
        }

        if (best < 0 || bestWeight <= 0)
        {
            return null;
        }

        var accent = Color.FromRgb(
            (byte)Math.Round(sumR[best] / bestWeight),
            (byte)Math.Round(sumG[best] / bestWeight),
            (byte)Math.Round(sumB[best] / bestWeight));
        accent = EnsureContrastOnBackdrop(accent, backdrop);
        accent = EnsureAccessibleAccent(accent).Accent;
        var onAccent = AccessibleForeground(accent);
        var scrim = Color.FromArgb(MaxScrimAlpha, accent.R, accent.G, accent.B);
        return new FullscreenPalette(accent, onAccent, scrim);
    }

    /// <summary>Lightens a low-contrast accent until it reads against the dark backdrop scrim.</summary>
    internal static Color EnsureContrastOnBackdrop(Color accent, Color backdrop)
    {
        var current = accent;
        for (var step = 0;
             step < 16 && ContrastRatio(current, backdrop) < MinimumContrastOnBackdrop;
             step++)
        {
            current = Color.FromRgb(
                MixChannel(current.R, 255, 0.2),
                MixChannel(current.G, 255, 0.2),
                MixChannel(current.B, 255, 0.2));
        }

        return current;
    }

    /// <summary>
    /// Picks black or white for the accent surface. Black or white always has an accessible
    /// ratio against some luminance, but the loop still clamps when a future accent rule lands
    /// closer to the small gap between the two.
    /// </summary>
    internal static (Color Accent, Color OnAccent) EnsureAccessibleAccent(Color accent)
    {
        var current = accent;
        for (var step = 0; step < 16; step++)
        {
            var foreground = AccessibleForeground(current);
            if (ContrastRatio(foreground, current) >= MinimumContrastOnAccent)
            {
                return (current, foreground);
            }

            current = foreground == Colors.White
                ? Color.FromRgb(
                    MixChannel(current.R, 0, 0.2),
                    MixChannel(current.G, 0, 0.2),
                    MixChannel(current.B, 0, 0.2))
                : Color.FromRgb(
                    MixChannel(current.R, 255, 0.2),
                    MixChannel(current.G, 255, 0.2),
                    MixChannel(current.B, 255, 0.2));
        }

        return (current, AccessibleForeground(current));
    }

    internal static Color AccessibleForeground(Color accent)
    {
        var white = ContrastRatio(Colors.White, accent);
        var black = ContrastRatio(Colors.Black, accent);
        return white >= black ? Colors.White : Colors.Black;
    }

    internal static double ContrastRatio(Color first, Color second)
    {
        var firstLuminance = RelativeLuminance(first);
        var secondLuminance = RelativeLuminance(second);
        var lighter = Math.Max(firstLuminance, secondLuminance);
        var darker = Math.Min(firstLuminance, secondLuminance);
        return (lighter + 0.05) / (darker + 0.05);
    }

    internal static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            var channel = value / 255d;
            return channel <= 0.04045
                ? channel / 12.92
                : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.R))
            + (0.7152 * Channel(color.G))
            + (0.0722 * Channel(color.B));
    }

    private static byte MixChannel(byte value, byte target, double amount) =>
        (byte)Math.Round(value + ((target - value) * amount));

    private static double Hue(byte r, byte g, byte b, byte max, int delta)
    {
        if (delta == 0)
        {
            return 0;
        }

        double hue;
        if (max == r)
        {
            hue = ((g - (double)b) / delta) % 6;
        }
        else if (max == g)
        {
            hue = ((b - (double)r) / delta) + 2;
        }
        else
        {
            hue = ((r - (double)g) / delta) + 4;
        }

        hue *= 60;
        return hue < 0 ? hue + 360 : hue;
    }

    private bool TryGetCached(string key, out FullscreenPalette palette)
    {
        lock (cacheLock)
        {
            if (!disposed && cacheIndex.TryGetValue(key, out var node))
            {
                cacheLru.Remove(node);
                cacheLru.AddFirst(node);
                palette = node.Value.Palette;
                return true;
            }
        }

        palette = default!;
        return false;
    }

    private void Store(string key, FullscreenPalette palette)
    {
        var bytes = EstimateBytes(key);
        lock (cacheLock)
        {
            if (disposed)
            {
                return;
            }

            if (cacheIndex.TryGetValue(key, out var existing))
            {
                cacheLru.Remove(existing);
                cacheIndex.Remove(key);
                cachedBytes -= existing.Value.Bytes;
            }

            var node = cacheLru.AddFirst(new CacheEntry(key, palette, bytes));
            cacheIndex[key] = node;
            cachedBytes += bytes;
            while (cacheIndex.Count > maxCacheEntries || cachedBytes > maxCacheBytes)
            {
                var oldest = cacheLru.Last;
                if (oldest is null)
                {
                    break;
                }

                cacheLru.RemoveLast();
                cacheIndex.Remove(oldest.Value.Key);
                cachedBytes -= oldest.Value.Bytes;
            }
        }
    }

    private static long EstimateBytes(string key) => (key.Length * 2L) + 96;

    public void Dispose()
    {
        lock (cacheLock)
        {
            disposed = true;
            cacheLru.Clear();
            cacheIndex.Clear();
            cachedBytes = 0;
        }
    }

    private sealed record CacheEntry(string Key, FullscreenPalette Palette, long Bytes);
}
