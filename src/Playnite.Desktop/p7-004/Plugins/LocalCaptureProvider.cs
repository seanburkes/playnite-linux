using System.Globalization;
using System.Text;
using Playnite.Core.Plugins;
using Playnite.Desktop.Shell;
using Playnite.Platform.Linux;

namespace Playnite.Desktop.Plugins;

/// <summary>
/// Built-in, read-only capture provider for app-owned screenshots under
/// <c>&lt;libraryDir&gt;/captures/&lt;game-id&gt;/</c>. It never scans at startup, never follows
/// links, and only reports regular, bounded png/jpg/jpeg/webp files.
/// </summary>
internal sealed class LocalCaptureProvider : IPlaynitePlugin, ICaptureProvider
{
    internal const string PluginId = "playnite.builtin.local-captures";
    internal const long MaxCaptureFileBytes = LibraryArtworkLoader.MaxImageFileBytes;
    internal const int MaxScannedEntries = 4096;
    internal const int MaxHeaderBytes = 4096;
    internal const int MaxCursorLength = 2048;

    private static readonly string[] AllowedExtensions = [".png", ".jpg", ".jpeg", ".webp"];

    private static readonly PluginDescriptor DescriptorValue = new(
        PluginId,
        Guid.Empty,
        "Local captures",
        new Version(1, 0, 0),
        PluginLoadKind.BuiltIn,
        PluginSurface.Core | PluginSurface.Fullscreen,
        PluginCapabilityKind.CaptureProviders,
        new PluginEntryPoints(),
        Description: "Read-only screenshots from the app-owned captures folder.");

    private readonly string? libraryRoot;
    private readonly LinuxRegularFileProbe probe = new();
    private Action<string>? log;
    private int scanCount;

    internal LocalCaptureProvider(string? libraryDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(libraryDirectory)
            || !Path.IsPathFullyQualified(libraryDirectory)
            || libraryDirectory.Contains('\0'))
        {
            return;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryDirectory));
        if (root.Length == 0)
        {
            return;
        }

        try
        {
            // A data directory symlink is a normal user setup; resolve it once, then reject
            // links below it so a capture file can never escape the app-owned folder.
            var info = new DirectoryInfo(root);
            if (info.LinkTarget is not null
                && info.ResolveLinkTarget(returnFinalTarget: true) is { } resolved
                && Directory.Exists(resolved.FullName))
            {
                root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved.FullName));
            }
        }
        catch (Exception exception) when (IsIoFailure(exception))
        {
            return;
        }

        // Keep the canonical path even when the profile folder does not exist yet; the
        // per-request validation below re-checks the root once the app creates it.
        libraryRoot = root;
    }

    public PluginDescriptor Descriptor => DescriptorValue;

    /// <inheritdoc/>
    public string ProviderId => PluginId;

    /// <inheritdoc/>
    public string DisplayName => "Local captures";

    /// <summary>Gets how many times this provider has enumerated a game's capture folder.</summary>
    internal int ScanCount => Volatile.Read(ref scanCount);

    public PluginRegistration Setup(PluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        log = context.Log;
        return new() { CaptureProviders = [this] };
    }

    /// <inheritdoc/>
    public async Task<bool> HasCapturesAsync(Guid gameId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (libraryRoot is not { } root || gameId == Guid.Empty)
        {
            return false;
        }

        try
        {
            return await Task.Run(() =>
            {
                Interlocked.Increment(ref scanCount);
                if (!TryResolveGameDirectory(root, gameId, out var directory))
                {
                    return false;
                }

                return ScanEntries(directory, stopAfterFirst: true).Count > 0;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            log?.Invoke($"Local capture probe failed ({exception.GetType().Name}).");
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<CapturePage> GetCapturesAsync(
        CapturePageRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.GameId == Guid.Empty)
        {
            return CapturePage.Failed(ProviderId, request.GameId, "A game is required to read captures.");
        }

        var pageSize = Math.Clamp(request.PageSize, 1, CapturePageLimits.MaxPageSize);
        try
        {
            return await Task.Run(
                () => ReadPage(request.GameId, request.Cursor, pageSize, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            log?.Invoke($"Local capture read failed ({exception.GetType().Name}).");
            // Provider failures stay behind the capability boundary as an honest empty page.
            return CapturePage.Failed(ProviderId, request.GameId, "Local captures are unavailable.");
        }
    }

    private CapturePage ReadPage(Guid gameId, string? cursor, int pageSize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (libraryRoot is not { } root)
        {
            return new CapturePage(ProviderId, gameId, [], 0, null, "unconfigured");
        }

        Interlocked.Increment(ref scanCount);
        if (!TryResolveGameDirectory(root, gameId, out var directory))
        {
            return new CapturePage(ProviderId, gameId, [], 0, null, "empty");
        }

        var entries = ScanEntries(directory, stopAfterFirst: false);
        entries.Sort(static (left, right) =>
        {
            var byTime = right.CapturedAt.UtcTicks.CompareTo(left.CapturedAt.UtcTicks);
            return byTime != 0 ? byTime : string.CompareOrdinal(right.Name, left.Name);
        });

        var revision = BuildRevision(entries);
        var start = 0;
        if (!string.IsNullOrWhiteSpace(cursor)
            && cursor.Length <= MaxCursorLength
            && TryDecodeCursor(cursor, out var cursorTicks, out var cursorName))
        {
            for (var index = 0; index < entries.Count; index++)
            {
                if (entries[index].CapturedAt.UtcTicks == cursorTicks
                    && string.Equals(entries[index].Name, cursorName, StringComparison.Ordinal))
                {
                    start = index + 1;
                    break;
                }
            }
        }

        var page = new List<PluginCaptureItem>(Math.Min(pageSize, Math.Max(0, entries.Count - start)));
        cancellationToken.ThrowIfCancellationRequested();
        for (var index = start; index < entries.Count && page.Count < pageSize; index++)
        {
            var entry = entries[index];
            page.Add(new PluginCaptureItem(
                entry.Name,
                gameId,
                entry.CapturedAt,
                entry.Path,
                entry.Path,
                entry.Width,
                entry.Height));
        }

        var nextCursor = start + page.Count < entries.Count && page.Count > 0
            ? EncodeCursor(entries[start + page.Count - 1])
            : null;
        return new CapturePage(ProviderId, gameId, page, entries.Count, nextCursor, revision);
    }

    private List<CaptureEntry> ScanEntries(string directory, bool stopAfterFirst)
    {
        var entries = new List<CaptureEntry>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                if (entries.Count >= MaxScannedEntries)
                {
                    break;
                }

                if (!TryDescribe(path, out var entry))
                {
                    continue;
                }

                entries.Add(entry);
                if (stopAfterFirst)
                {
                    break;
                }
            }
        }
        catch (Exception exception) when (IsIoFailure(exception))
        {
            // A partial scan can still serve the entries it already validated.
            return entries;
        }

        return entries;
    }

    private bool TryDescribe(string path, out CaptureEntry entry)
    {
        entry = default;
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name)
            || name.Length > 255
            || name.StartsWith('.')
            || name.Any(char.IsControl))
        {
            return false;
        }

        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (!AllowedExtensions.Contains(extension, StringComparer.Ordinal))
        {
            return false;
        }

        if (!probe.IsRegularFile(path))
        {
            return false;
        }

        try
        {
            // OpenPackageFile re-verifies the leaf is a regular inode without following links.
            using var stream = probe.OpenPackageFile(path);
            var length = stream.Length;
            if (length <= 0 || length > MaxCaptureFileBytes)
            {
                return false;
            }

            var header = new byte[MaxHeaderBytes];
            var read = stream.ReadAtLeast(header, 12, throwOnEndOfStream: false);
            if (read < 12)
            {
                return false;
            }

            var bytes = header.AsSpan(0, read);
            var format = DetectFormat(bytes);
            if (format is CaptureFormat.Unknown || !MatchesExtension(extension, format))
            {
                return false;
            }

            if (format == CaptureFormat.Png && read < 24)
            {
                return false;
            }

            if (!LibraryArtworkLoader.ValidateImageDimensions(bytes))
            {
                return false;
            }

            int? width = null;
            int? height = null;
            if (LibraryArtworkLoader.TryReadImageDimensions(bytes, out var knownWidth, out var knownHeight)
                && knownWidth > 0 && knownHeight > 0)
            {
                width = knownWidth;
                height = knownHeight;
            }

            var capturedAt = File.GetLastWriteTimeUtc(path);
            entry = new CaptureEntry(
                name,
                path,
                new DateTimeOffset(DateTime.SpecifyKind(capturedAt, DateTimeKind.Utc)),
                length,
                width,
                height);
            return true;
        }
        catch (Exception exception) when (IsIoFailure(exception))
        {
            return false;
        }
    }

    private static bool TryResolveGameDirectory(string root, Guid gameId, out string directory)
    {
        directory = string.Empty;
        if (!IsRealDirectory(root))
        {
            return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(root, "captures", gameId.ToString("D")));
        if (!IsWithin(root, candidate))
        {
            return false;
        }

        // Reject a symlinked captures folder or game folder instead of resolving outside the root.
        var current = root;
        foreach (var part in Path.GetRelativePath(root, candidate)
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!IsRealDirectory(current))
            {
                return false;
            }
        }

        directory = candidate;
        return true;
    }

    private static bool IsWithin(string root, string candidate)
    {
        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return string.Equals(candidate, root, StringComparison.Ordinal)
            || candidate.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static bool IsRealDirectory(string path)
    {
        try
        {
            return Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null;
        }
        catch (Exception exception) when (IsIoFailure(exception))
        {
            return false;
        }
    }

    private static string BuildRevision(List<CaptureEntry> entries)
    {
        var hash = 14695981039346656037UL;
        foreach (var entry in entries)
        {
            hash = Mix(hash, (ulong)entry.CapturedAt.UtcTicks);
            hash = Mix(hash, (ulong)entry.Length);
            foreach (var character in entry.Name)
            {
                hash = Mix(hash, character);
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"v1:{entries.Count}:{hash:x16}");

        static ulong Mix(ulong hash, ulong value)
        {
            hash ^= value;
            hash *= 1099511628211UL;
            return hash;
        }
    }

    private static string EncodeCursor(CaptureEntry entry) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"{entry.CapturedAt.UtcTicks}:{entry.Name}")));

    private static bool TryDecodeCursor(string cursor, out long ticks, out string name)
    {
        ticks = 0;
        name = string.Empty;
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            var separator = decoded.IndexOf(':');
            if (separator <= 0 || !long.TryParse(decoded.AsSpan(0, separator),
                    NumberStyles.None, CultureInfo.InvariantCulture, out ticks))
            {
                return false;
            }

            name = decoded[(separator + 1)..];
            return name.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static CaptureFormat DetectFormat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return CaptureFormat.Png;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return CaptureFormat.Jpeg;
        }

        if (bytes.Length >= 12
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return CaptureFormat.WebP;
        }

        return CaptureFormat.Unknown;
    }

    private static bool MatchesExtension(string extension, CaptureFormat format) => format switch
    {
        CaptureFormat.Png => extension == ".png",
        CaptureFormat.Jpeg => extension is ".jpg" or ".jpeg",
        CaptureFormat.WebP => extension == ".webp",
        _ => false,
    };

    private static bool IsIoFailure(Exception exception) => exception is
        IOException or UnauthorizedAccessException or InvalidDataException
        or PlatformNotSupportedException or ArgumentException or NotSupportedException
        or System.Security.SecurityException;

    private enum CaptureFormat
    {
        Unknown = 0,
        Png = 1,
        Jpeg = 2,
        WebP = 3,
    }

    private readonly record struct CaptureEntry(
        string Name,
        string Path,
        DateTimeOffset CapturedAt,
        long Length,
        int? Width,
        int? Height);
}
