using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Playnite.Platform;
using Playnite.Platform.Linux;
using Playnite.Steam;

namespace Playnite.Desktop.Shell;

internal enum ArtworkSlot
{
    Cover,
    Hero,
}

/// <summary>A validated local artwork file and the revision that identifies its exact bytes.</summary>
internal sealed record ArtworkAsset(string Path, string Key);

/// <summary>A small decoded artwork sample used for deterministic palette extraction.</summary>
internal sealed record PaletteThumbnail(byte[] Bgra, int Width, int Height, int Stride);

/// <summary>
/// Resolves local and Steam librarycache artwork safely and decodes images off the UI thread
/// with handle-bound Linux reads and a bounded in-memory LRU byte cache.
/// </summary>
internal sealed class LibraryArtworkLoader : IDisposable
{
    internal const long MaxImageFileBytes = 8 * 1024 * 1024;
    internal const int MaxImageDimension = 16384;
    internal const long MaxImagePixels = 64_000_000;
    internal const int MaxDecodeWorkers = 2;
    internal const int ArtworkKeyVersion = 1;

    private static readonly string[] CoverFileNames =
        ["header.jpg", "library_600x900.jpg", "library_capsule.jpg", "capsule_616x353.jpg"];
    private static readonly string[] HeroFileNames =
        ["library_hero.jpg", "header.jpg"];

    private readonly string databaseDirectory;
    private readonly IReadOnlyList<string>? steamRootsOverride;
    private readonly IReadOnlyList<string>? heroicRootsOverride;
    private readonly int maxCacheEntries;
    private readonly long maxCacheBytes;
    private readonly object cacheLock = new();
    private readonly object steamRootsLock = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> cacheIndex = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> cacheLru = new();
    private readonly LinuxBoundedFileReader boundedReader = new();
    private readonly SemaphoreSlim decodeSlots = new(MaxDecodeWorkers, MaxDecodeWorkers);

    private IReadOnlyList<string>? discoveredSteamRoots;
    private IReadOnlyList<string>? discoveredHeroicRoots;
    private long cachedBytes;
    private int decodeCount;
    private int paletteDecodeCount;
    private volatile bool disposed;

    public LibraryArtworkLoader(
        string databasePath,
        IReadOnlyList<string>? steamRootsOverride = null,
        int maxCacheEntries = 64,
        long maxCacheBytes = 16 * 1024 * 1024,
        IReadOnlyList<string>? heroicRootsOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCacheEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCacheBytes);

        var fullDb = Path.GetFullPath(databasePath);
        databaseDirectory = ResolveRealDirectory(Path.GetDirectoryName(fullDb) ?? Path.GetPathRoot(fullDb)!);
        this.steamRootsOverride = steamRootsOverride;
        this.heroicRootsOverride = heroicRootsOverride;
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

    /// <summary>Gets how many artwork bitmaps have been decoded for display or palette sampling.</summary>
    internal int DecodeCount => Volatile.Read(ref decodeCount);

    /// <summary>Gets how many palette thumbnails have been decoded through the shared decode slots.</summary>
    internal int PaletteDecodeCount => Volatile.Read(ref paletteDecodeCount);

    public string? ResolveArtworkPath(LibraryRow row, ArtworkSlot slot)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (disposed)
        {
            return null;
        }

        var explicitPath = slot == ArtworkSlot.Cover
            ? row.CoverImage
            : !string.IsNullOrWhiteSpace(row.BackgroundImage) ? row.BackgroundImage : row.CoverImage;

        if (!string.IsNullOrWhiteSpace(explicitPath)
            && ResolveExplicitPath(explicitPath) is { } resolvedExplicit)
        {
            return resolvedExplicit;
        }

        if (row.IsSteam
            && uint.TryParse(row.GameId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId)
            && appId > 0)
        {
            return ResolveSteamCachePath(appId, slot);
        }

        return null;
    }

    /// <summary>
    /// Resolves the same validated local asset as <see cref="ResolveArtworkPath"/> and adds its
    /// file revision so callers can cache derived data against the exact bytes, not just a path.
    /// </summary>
    internal ArtworkAsset? ResolveArtworkAsset(LibraryRow row, ArtworkSlot slot)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (disposed)
        {
            return null;
        }

        var path = ResolveArtworkPath(row, slot);
        if (path is null || !TryReadRevision(path, out var revision))
        {
            return null;
        }

        return new ArtworkAsset(path, BuildArtworkKey(path, revision));
    }

    /// <summary>Gets whether a resolved asset still refers to the same file revision.</summary>
    internal bool IsArtworkAssetCurrent(ArtworkAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return !disposed
            && TryReadRevision(asset.Path, out var revision)
            && string.Equals(BuildArtworkKey(asset.Path, revision), asset.Key, StringComparison.Ordinal);
    }

    internal static string BuildArtworkKey(
        string path, long length, long lastWriteTimeTicks, ulong fingerprint) =>
        string.Create(CultureInfo.InvariantCulture,
            $"artwork-v{ArtworkKeyVersion}|{path}|{length}|{lastWriteTimeTicks}|{fingerprint}");

    private static string BuildArtworkKey(string path, ArtworkRevision revision) =>
        BuildArtworkKey(path, revision.Length, revision.LastWriteTimeTicks, revision.Fingerprint);

    private static bool TryReadRevision(string path, out ArtworkRevision revision)
    {
        revision = default;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxImageFileBytes)
            {
                return false;
            }

            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096, FileOptions.RandomAccess);
            var fingerprint = SampleFingerprint(stream, info.Length);
            revision = new ArtworkRevision(info.Length, info.LastWriteTimeUtc.Ticks, fingerprint);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static ulong SampleFingerprint(FileStream stream, long length)
    {
        const int sampleSize = 512;
        const ulong offsetBasis = 14695981039346656037;
        const ulong prime = 1099511628211;
        Span<byte> buffer = stackalloc byte[sampleSize];
        var hash = offsetBasis ^ (ulong)length;
        var middle = Math.Max(0, (length / 2) - (sampleSize / 2));
        var last = Math.Max(0, length - sampleSize);
        hash = SampleRange(stream, 0, buffer, hash);
        if (middle > 0)
        {
            hash = SampleRange(stream, middle, buffer, hash);
        }

        if (last > middle)
        {
            hash = SampleRange(stream, last, buffer, hash);
        }

        return hash;

        static ulong SampleRange(FileStream stream, long offset, Span<byte> buffer, ulong hash)
        {
            stream.Position = offset;
            var total = 0;
            while (total < buffer.Length)
            {
                var read = stream.Read(buffer[total..]);
                if (read <= 0)
                {
                    break;
                }

                total += read;
            }

            for (var index = 0; index < total; index++)
            {
                hash ^= buffer[index];
                hash *= prime;
            }

            return (hash ^ (ulong)offset) * prime;
        }
    }

    public Task<Bitmap?> LoadBitmapAsync(
        LibraryRow row,
        ArtworkSlot slot,
        int decodeWidth,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(decodeWidth);
        cancellationToken.ThrowIfCancellationRequested();

        if (disposed)
        {
            return Task.FromResult<Bitmap?>(null);
        }

        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (disposed)
            {
                return null;
            }

            var path = ResolveArtworkPath(row, slot);
            if (path is null || disposed)
            {
                return null;
            }

            try
            {
                var bytes = GetOrReadBytes(path, cancellationToken);
                if (bytes is null || bytes.Length == 0 || disposed)
                {
                    return null;
                }

                if (!ValidateImageDimensions(bytes))
                {
                    return null;
                }

                await decodeSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bitmap = DecodeBitmap(bytes, decodeWidth);
                    if (bitmap is not null)
                    {
                        Interlocked.Increment(ref decodeCount);
                    }

                    return bitmap;
                }
                finally
                {
                    decodeSlots.Release();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (IsDecodeOrIoFailure(exception))
            {
                return null;
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Decodes a validated local image path on a shared artwork decode worker. The caller is
    /// responsible for the path coming from a capability that already verified containment.
    /// </summary>
    internal Task<Bitmap?> LoadBitmapFromPathAsync(
        string path,
        int decodeWidth,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(decodeWidth);
        cancellationToken.ThrowIfCancellationRequested();

        if (disposed || !Path.IsPathFullyQualified(path) || path.Contains('\0'))
        {
            return Task.FromResult<Bitmap?>(null);
        }

        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (disposed)
            {
                return null;
            }

            try
            {
                // The bounded reader refuses symlinks, FIFOs and other non-regular leaves, and
                // caps the bytes read, so a misbehaving capture path cannot hang or exhaust memory.
                var bytes = GetOrReadBytes(path, cancellationToken);
                if (bytes is null || bytes.Length == 0 || disposed || !ValidateImageDimensions(bytes))
                {
                    return null;
                }

                await decodeSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bitmap = DecodeBitmap(bytes, decodeWidth);
                    if (bitmap is not null)
                    {
                        Interlocked.Increment(ref decodeCount);
                    }

                    return bitmap;
                }
                finally
                {
                    decodeSlots.Release();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (IsDecodeOrIoFailure(exception))
            {
                return null;
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Decodes a bounded longest-edge thumbnail on a shared artwork decode worker. The
    /// returned pixels are BGRA in the target framebuffer layout.
    /// </summary>
    internal Task<PaletteThumbnail?> LoadPaletteThumbnailAsync(
        ArtworkAsset asset, int longestEdge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(longestEdge);
        cancellationToken.ThrowIfCancellationRequested();

        if (disposed)
        {
            return Task.FromResult<PaletteThumbnail?>(null);
        }

        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (disposed)
            {
                return null;
            }

            try
            {
                var bytes = GetOrReadBytes(asset.Path, cancellationToken);
                if (bytes is null || bytes.Length == 0 || disposed || !ValidateImageDimensions(bytes))
                {
                    return null;
                }

                if (!IsArtworkAssetCurrent(asset))
                {
                    return null;
                }

                await decodeSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var thumbnail = DecodePaletteThumbnail(bytes, longestEdge);
                    if (thumbnail is not null)
                    {
                        Interlocked.Increment(ref paletteDecodeCount);
                    }

                    return thumbnail;
                }
                finally
                {
                    decodeSlots.Release();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (IsDecodeOrIoFailure(exception))
            {
                return null;
            }
        }, cancellationToken);
    }

    internal Task<byte[]?> GetOrReadBytesAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => GetOrReadBytes(path, cancellationToken), cancellationToken);
    }

    private byte[]? GetOrReadBytes(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hasCurrentRevision = TryReadRevision(path, out var currentRevision);
        lock (cacheLock)
        {
            if (disposed)
            {
                return null;
            }

            if (cacheIndex.TryGetValue(path, out var existing))
            {
                if (hasCurrentRevision && existing.Value.Revision == currentRevision)
                {
                    cacheLru.Remove(existing);
                    cacheLru.AddFirst(existing);
                    return existing.Value.Bytes;
                }

                // A replaced file must never hand old bytes to a new palette key.
                cacheLru.Remove(existing);
                cacheIndex.Remove(path);
                cachedBytes -= existing.Value.Bytes.LongLength;
            }
        }

        var loaded = ReadValidatedBytes(path, cancellationToken);
        if (loaded is null || loaded.Length == 0 || loaded.Length > maxCacheBytes)
        {
            return loaded;
        }

        if (!hasCurrentRevision)
        {
            return loaded;
        }

        // Store the revision observed before the read. A replacement racing this read then
        // causes a harmless extra re-read on the next request rather than pairing old bytes
        // with a newer revision.
        var storedRevision = currentRevision;
        lock (cacheLock)
        {
            if (disposed)
            {
                return null;
            }

            if (!cacheIndex.TryGetValue(path, out _))
            {
                var entry = new CacheEntry(path, loaded, storedRevision);
                var node = cacheLru.AddFirst(entry);
                cacheIndex[path] = node;
                cachedBytes += loaded.Length;

                while (cacheIndex.Count > maxCacheEntries || cachedBytes > maxCacheBytes)
                {
                    var oldest = cacheLru.Last;
                    if (oldest is null)
                    {
                        break;
                    }

                    cacheLru.RemoveLast();
                    cacheIndex.Remove(oldest.Value.Key);
                    cachedBytes -= oldest.Value.Bytes.LongLength;
                }
            }
        }

        return loaded;
    }

    private byte[]? ReadValidatedBytes(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsLinux())
        {
            var result = boundedReader.Read(path, (int)MaxImageFileBytes);
            return result.Status == BoundedFileReadStatus.Ok && result.Bytes is { Length: > 0 }
                ? result.Bytes
                : null;
        }

        return null;
    }

    private static Bitmap? DecodeBitmap(byte[] bytes, int decodeWidth)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return Bitmap.DecodeToWidth(stream, decodeWidth);
    }

    private static Bitmap DecodeBoundedThumbnail(byte[] bytes, int longestEdge)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        if (TryReadImageDimensions(bytes, out var width, out var height) && width > 0 && height > 0)
        {
            return height > width
                ? Bitmap.DecodeToHeight(stream, Math.Min(height, longestEdge))
                : Bitmap.DecodeToWidth(stream, Math.Min(width, longestEdge));
        }

        return Bitmap.DecodeToWidth(stream, longestEdge);
    }

    private static PaletteThumbnail? DecodePaletteThumbnail(byte[] bytes, int longestEdge)
    {
        using var decoded = DecodeBoundedThumbnail(bytes, longestEdge);
        var width = decoded.PixelSize.Width;
        var height = decoded.PixelSize.Height;
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var scale = Math.Min(1d, longestEdge / (double)Math.Max(width, height));
        var targetWidth = Math.Max(1, (int)Math.Round(width * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(height * scale));
        Bitmap? scaled = null;
        try
        {
            Bitmap source = decoded;
            if (targetWidth != width || targetHeight != height)
            {
                scaled = decoded.CreateScaledBitmap(
                    new PixelSize(targetWidth, targetHeight), BitmapInterpolationMode.MediumQuality);
                source = scaled;
            }

            using var target = new WriteableBitmap(
                source.PixelSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            using var framebuffer = target.Lock();
            source.CopyPixels(framebuffer);
            var buffer = new byte[framebuffer.RowBytes * source.PixelSize.Height];
            Marshal.Copy(framebuffer.Address, buffer, 0, buffer.Length);
            return new PaletteThumbnail(buffer, source.PixelSize.Width, source.PixelSize.Height, framebuffer.RowBytes);
        }
        finally
        {
            scaled?.Dispose();
        }
    }

    private static bool IsDecodeOrIoFailure(Exception exception)
    {
        if (exception is InvalidOperationException invalidOp
            && invalidOp.Message.Contains("IPlatformRenderInterface", StringComparison.Ordinal))
        {
            return false;
        }

        return exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or ArgumentException
            or NotSupportedException
            or InvalidOperationException
            or ArithmeticException
            or BadImageFormatException;
    }

    internal static bool ValidateImageDimensions(ReadOnlySpan<byte> bytes)
    {
        if (!TryReadImageDimensions(bytes, out var width, out var height))
        {
            // Unknown headers are left to Avalonia/Skia; malformed data returns null during decode.
            return true;
        }

        return width > 0
            && height > 0
            && width <= MaxImageDimension
            && height <= MaxImageDimension
            && (long)width * height <= MaxImagePixels;
    }

    internal static bool TryReadImageDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;

        // PNG signature + IHDR chunk.
        if (bytes.Length >= 24
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A
            && bytes[12] == (byte)'I' && bytes[13] == (byte)'H' && bytes[14] == (byte)'D' && bytes[15] == (byte)'R')
        {
            var w = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
            var h = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
            width = w > int.MaxValue ? int.MaxValue : (int)w;
            height = h > int.MaxValue ? int.MaxValue : (int)h;
            return true;
        }

        // GIF87a / GIF89a logical screen descriptor.
        if (bytes.Length >= 10
            && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F'
            && bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a')
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(8, 2));
            return true;
        }

        // BMP ("BM") BITMAPINFOHEADER+.
        if (bytes.Length >= 26 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            var rawW = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(18, 4));
            var rawH = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(22, 4));
            width = rawW <= 0 ? 0 : rawW;
            height = rawH == int.MinValue ? int.MaxValue : Math.Abs(rawH);
            return true;
        }

        // JPEG SOF0..SOF3, SOF5..SOF7, SOF9..SOF11, SOF13..SOF15.
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            var offset = 2;
            while (offset + 4 <= bytes.Length)
            {
                if (bytes[offset] != 0xFF)
                {
                    break;
                }

                while (offset < bytes.Length && bytes[offset] == 0xFF)
                {
                    offset++;
                }

                if (offset >= bytes.Length)
                {
                    break;
                }

                var marker = bytes[offset++];
                if (marker is 0x00 or 0xD8 or 0xD9 or (>= 0xD0 and <= 0xD7) or 0x01)
                {
                    continue;
                }

                if (offset + 2 > bytes.Length)
                {
                    break;
                }

                var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset, 2));
                if (segmentLength < 2 || offset + segmentLength > bytes.Length)
                {
                    break;
                }

                if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC) && segmentLength >= 7)
                {
                    height = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 3, 2));
                    width = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 5, 2));
                    return true;
                }

                offset += segmentLength;
            }
        }

        // WebP RIFF container: VP8 (lossy), VP8L (lossless) or VP8X (extended).
        if (bytes.Length >= 30
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            var chunk = bytes.Slice(12, 4);
            if (chunk.SequenceEqual("VP8 "u8)
                && bytes[23] == 0x9D && bytes[24] == 0x01 && bytes[25] == 0x2A)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(26, 2)) & 0x3FFF;
                height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(28, 2)) & 0x3FFF;
                return width > 0 && height > 0;
            }

            if (chunk.SequenceEqual("VP8L"u8) && bytes[20] == 0x2F)
            {
                int b1 = bytes[21];
                int b2 = bytes[22];
                int b3 = bytes[23];
                int b4 = bytes[24];
                width = (b1 | ((b2 & 0x3F) << 8)) + 1;
                height = (((b2 >> 6) | (b3 << 2) | ((b4 & 0x0F) << 10))) + 1;
                return true;
            }

            if (chunk.SequenceEqual("VP8X"u8))
            {
                width = (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)) + 1;
                height = (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16)) + 1;
                return true;
            }
        }

        return false;
    }

    private string? ResolveExplicitPath(string rawPath)
    {
        if (rawPath.Contains('\0', StringComparison.Ordinal)
            || rawPath.Contains("://", StringComparison.Ordinal)
            || Uri.TryCreate(rawPath, UriKind.Absolute, out var uri) && uri.Scheme != Uri.UriSchemeFile)
        {
            return null;
        }

        var normalized = rawPath.Replace('\\', '/');
        if (Path.IsPathRooted(rawPath))
        {
            if (ResolveSafeExistingFile(rawPath, databaseDirectory) is { } inDb)
            {
                return inDb;
            }

            foreach (var steamRoot in GetSteamRoots())
            {
                if (ResolveSafeExistingFile(rawPath, steamRoot) is { } inSteam)
                {
                    return inSteam;
                }
            }

            foreach (var heroicRoot in GetHeroicRoots())
            {
                if (ResolveSafeExistingFile(rawPath, heroicRoot) is { } inHeroic)
                {
                    return inHeroic;
                }
            }

            return null;
        }

        if (normalized.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            return null;
        }

        var directCandidate = Path.Combine(databaseDirectory, normalized);
        if (ResolveSafeExistingFile(directCandidate, databaseDirectory) is { } direct)
        {
            return direct;
        }

        var filesCandidate = Path.Combine(databaseDirectory, "files", normalized);
        return ResolveSafeExistingFile(filesCandidate, databaseDirectory);
    }

    private string? ResolveSteamCachePath(uint appId, ArtworkSlot slot)
    {
        var names = slot == ArtworkSlot.Cover ? CoverFileNames : HeroFileNames;
        var appDirFragment = Path.Combine("appcache", "librarycache", appId.ToString(CultureInfo.InvariantCulture));
        foreach (var root in GetSteamRoots())
        {
            var appCacheDir = Path.Combine(root, appDirFragment);
            if (!Directory.Exists(appCacheDir))
            {
                continue;
            }

            foreach (var fileName in names)
            {
                if (ResolveSafeExistingFile(Path.Combine(appCacheDir, fileName), root) is { } directHit)
                {
                    return directHit;
                }
            }

            // Steam 2024+ client cache layout places artwork under 40-char SHA1 subdirectories.
            string[] subdirectories;
            try
            {
                subdirectories = Directory.GetDirectories(appCacheDir);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            Array.Sort(subdirectories, StringComparer.Ordinal);
            foreach (var subdir in subdirectories)
            {
                var leaf = Path.GetFileName(subdir);
                if (!IsHex40(leaf))
                {
                    continue;
                }

                foreach (var fileName in names)
                {
                    if (ResolveSafeExistingFile(Path.Combine(subdir, fileName), root) is { } hashedHit)
                    {
                        return hashedHit;
                    }
                }
            }
        }

        return null;
    }

    private IReadOnlyList<string> GetSteamRoots()
    {
        lock (steamRootsLock)
        {
            if (discoveredSteamRoots is not null)
            {
                return discoveredSteamRoots;
            }

            if (steamRootsOverride is not null)
            {
                discoveredSteamRoots = steamRootsOverride
                    .Where(Path.IsPathFullyQualified)
                    .Select(ResolveRealDirectory)
                    .Where(Directory.Exists)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                return discoveredSteamRoots;
            }

            var env = new LinuxEnvironment();
            var paths = new LinuxPaths(env, new LinuxFileSystem());
            var discovery = SteamDiscovery.Discover(env, paths, new SteamFileSystem(boundedReader));
            var roots = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(discovery.Root) && Directory.Exists(discovery.Root))
            {
                var resolvedRoot = ResolveRealDirectory(discovery.Root);
                if (!string.IsNullOrWhiteSpace(resolvedRoot) && seen.Add(resolvedRoot))
                {
                    roots.Add(resolvedRoot);
                }
            }

            foreach (var library in discovery.Libraries)
            {
                if (library.IsAvailable
                    && !string.IsNullOrWhiteSpace(library.ResolvedPath)
                    && Directory.Exists(library.ResolvedPath))
                {
                    var resolvedLib = ResolveRealDirectory(library.ResolvedPath);
                    if (!string.IsNullOrWhiteSpace(resolvedLib) && seen.Add(resolvedLib))
                    {
                        roots.Add(resolvedLib);
                    }
                }
            }

            discoveredSteamRoots = roots;
            return discoveredSteamRoots;
        }
    }

    private IReadOnlyList<string> GetHeroicRoots()
    {
        lock (steamRootsLock)
        {
            if (discoveredHeroicRoots is not null)
            {
                return discoveredHeroicRoots;
            }

            if (heroicRootsOverride is not null)
            {
                discoveredHeroicRoots = heroicRootsOverride
                    .Where(Path.IsPathFullyQualified)
                    .Select(ResolveRealDirectory)
                    .Where(Directory.Exists)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                return discoveredHeroicRoots;
            }

            var resolved = HeroicLibrarySyncRunner.DiscoverConfigRoots(new LinuxEnvironment());
            if (resolved.Count > 0)
            {
                discoveredHeroicRoots = resolved;
            }

            return resolved;
        }
    }

    private static string? ResolveSafeExistingFile(string candidatePath, string allowedRoot)
    {
        try
        {
            var full = Path.GetFullPath(candidatePath);
            var candidateParent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(candidateParent))
            {
                return null;
            }

            var resolvedCandidateParent = ResolveRealDirectory(candidateParent);
            var candidateCanonical = Path.Combine(resolvedCandidateParent, Path.GetFileName(full));
            if (!IsWithinDirectory(candidateCanonical, allowedRoot))
            {
                return null;
            }

            if (!File.Exists(candidateCanonical))
            {
                return null;
            }

            var fileInfo = new FileInfo(candidateCanonical);
            if (fileInfo.LinkTarget is not null || (fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                var resolvedTarget = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                if (resolvedTarget is null || !resolvedTarget.Exists)
                {
                    return null;
                }

                full = resolvedTarget.FullName;
                var resolvedParent = ResolveRealDirectory(Path.GetDirectoryName(full)!);
                candidateCanonical = Path.Combine(resolvedParent, Path.GetFileName(full));
                if (!IsWithinDirectory(candidateCanonical, allowedRoot))
                {
                    return null;
                }

                fileInfo = new FileInfo(candidateCanonical);
            }

            if (fileInfo.Length <= 0 || fileInfo.Length > MaxImageFileBytes)
            {
                return null;
            }

            return candidateCanonical;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsWithinDirectory(string candidatePath, string rootDirectory)
    {
        var normalizedRoot = Path.EndsInDirectorySeparator(rootDirectory)
            ? rootDirectory
            : rootDirectory + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(normalizedRoot, StringComparison.Ordinal);
    }

    private static string ResolveRealDirectory(string directory)
    {
        var path = Path.GetFullPath(directory);
        for (var pass = 0; pass < 16; pass++)
        {
            var root = Path.GetPathRoot(path) ?? string.Empty;
            var current = root;
            var redirected = false;
            var segments = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);
                if (!Directory.Exists(current))
                {
                    continue;
                }

                var resolved = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (!string.IsNullOrEmpty(resolved)
                    && !string.Equals(Path.TrimEndingDirectorySeparator(resolved), Path.TrimEndingDirectorySeparator(current), StringComparison.Ordinal))
                {
                    path = i + 1 < segments.Length
                        ? Path.Combine([resolved, .. segments[(i + 1)..]])
                        : resolved;
                    redirected = true;
                    break;
                }
            }

            if (!redirected)
            {
                return root.Length > 0 && current == root ? root : Path.TrimEndingDirectorySeparator(current);
            }
        }

        return Path.TrimEndingDirectorySeparator(path);
    }

    private static bool IsHex40(string value)
    {
        if (value.Length != 40)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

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

    private readonly record struct ArtworkRevision(
        long Length, long LastWriteTimeTicks, ulong Fingerprint);

    private sealed record CacheEntry(string Key, byte[] Bytes, ArtworkRevision Revision);
}
