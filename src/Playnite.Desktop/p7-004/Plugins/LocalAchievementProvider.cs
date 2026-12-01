using System.Globalization;
using System.Text;
using System.Text.Json;
using Playnite.Core.Plugins;
using Playnite.Desktop.Shell;
using Playnite.Platform;
using Playnite.Platform.Linux;

namespace Playnite.Desktop.Plugins;

/// <summary>
/// Built-in, read-only achievement provider for one app-owned JSON document per game at
/// <c>&lt;libraryDir&gt;/achievements/&lt;game-id&gt;.json</c>. It never scans at startup,
/// never follows links, and only reports records whose declared icon is a regular bounded
/// image under the same folder.
/// </summary>
internal sealed class LocalAchievementProvider : IPlaynitePlugin, IAchievementProvider
{
    internal const string PluginId = "playnite.builtin.local-achievements";
    internal const long MaxDocumentBytes = 1024 * 1024;
    internal const int MaxAchievements = 500;
    internal const int MaxProviderNameLength = 80;
    internal const int MaxAchievementIdLength = 128;
    internal const int MaxNameLength = 200;
    internal const int MaxDescriptionLength = 2000;
    internal const int MaxIconPathLength = 256;
    internal const long MaxIconBytes = LibraryArtworkLoader.MaxImageFileBytes;
    internal const int MaxJsonDepth = 8;
    internal const int MaxCursorLength = 2048;
    internal const int MaxProgressTotal = 1_000_000;
    internal const int MaxHeaderBytes = 4096;

    private static readonly string[] AllowedExtensions = [".png", ".jpg", ".jpeg", ".webp"];
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = MaxJsonDepth,
    };

    private static readonly PluginDescriptor DescriptorValue = new(
        PluginId,
        Guid.Empty,
        "Local achievements",
        new Version(1, 0, 0),
        PluginLoadKind.BuiltIn,
        PluginSurface.Core | PluginSurface.Fullscreen,
        PluginCapabilityKind.Achievements,
        new PluginEntryPoints(),
        Description: "Read-only achievements from the app-owned achievements folder.");

    private readonly string? libraryRoot;
    private readonly LinuxRegularFileProbe probe = new();
    private readonly LinuxBoundedFileReader reader = new();
    private Action<string>? log;
    private int scanCount;

    internal LocalAchievementProvider(string? libraryDirectory = null)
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
            // links below it so an achievement file can never escape the app-owned folder.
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

        // Keep the canonical path even when the profile folder does not exist yet; each
        // request re-checks the root once the app creates it.
        libraryRoot = root;
    }

    public PluginDescriptor Descriptor => DescriptorValue;

    /// <inheritdoc/>
    public string ProviderId => PluginId;

    /// <inheritdoc/>
    public string DisplayName => "Local achievements";

    /// <summary>Gets how many times this provider has read a game's achievement document.</summary>
    internal int ScanCount => Volatile.Read(ref scanCount);

    public PluginRegistration Setup(PluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        log = context.Log;
        return new() { AchievementProviders = [this] };
    }

    /// <inheritdoc/>
    public async Task<bool> HasAchievementsAsync(Guid gameId, CancellationToken cancellationToken)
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
                var document = ReadDocument(root, gameId, stopAfterFirst: true, cancellationToken);
                return document.Status == DocumentStatus.Ok && document.Entries.Count > 0;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            log?.Invoke($"Local achievement probe failed ({exception.GetType().Name}).");
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<AchievementPage> GetAchievementsAsync(
        AchievementPageRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.GameId == Guid.Empty)
        {
            return AchievementPage.Failed(ProviderId, request.GameId, "A game is required to read achievements.");
        }

        var pageSize = Math.Clamp(request.PageSize, 1, AchievementPageLimits.MaxPageSize);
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
            log?.Invoke($"Local achievement read failed ({exception.GetType().Name}).");
            // Provider failures stay behind the capability boundary as an honest failed page.
            return AchievementPage.Failed(ProviderId, request.GameId, "Local achievements are unavailable.");
        }
    }

    private AchievementPage ReadPage(Guid gameId, string? cursor, int pageSize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (libraryRoot is not { } root)
        {
            return new AchievementPage(ProviderId, DisplayName, gameId, [], 0, null, "unconfigured");
        }

        var document = ReadDocument(root, gameId, stopAfterFirst: false, cancellationToken);
        if (document.Status == DocumentStatus.Empty)
        {
            return new AchievementPage(ProviderId, DisplayName, gameId, [], 0, null, "empty");
        }

        if (document.Status == DocumentStatus.Invalid)
        {
            return AchievementPage.Failed(ProviderId, gameId, document.Error ?? "Achievement data is invalid.");
        }

        var entries = document.Entries;
        var providerName = document.ProviderName ?? DisplayName;
        entries.Sort(CompareEntries);
        var revision = BuildRevision(document.Bytes!);
        var start = 0;
        if (!string.IsNullOrWhiteSpace(cursor)
            && cursor.Length <= MaxCursorLength
            && TryDecodeCursor(cursor, out var cursorKey))
        {
            for (var index = 0; index < entries.Count; index++)
            {
                if (string.Equals(entries[index].SortKey, cursorKey, StringComparison.Ordinal))
                {
                    start = index + 1;
                    break;
                }
            }
        }

        var page = new List<PluginAchievementItem>(Math.Min(pageSize, Math.Max(0, entries.Count - start)));
        cancellationToken.ThrowIfCancellationRequested();
        for (var index = start; index < entries.Count && page.Count < pageSize; index++)
        {
            var entry = entries[index];
            page.Add(new PluginAchievementItem(
                gameId,
                ProviderId,
                entry.Id,
                entry.Name,
                entry.Description,
                entry.IconPath,
                entry.Unlocked,
                entry.UnlockedAt,
                entry.CurrentProgress,
                entry.TotalProgress,
                entry.SortKey));
        }

        var nextCursor = start + page.Count < entries.Count && page.Count > 0
            ? EncodeCursor(entries[start + page.Count - 1].SortKey)
            : null;
        return new AchievementPage(ProviderId, providerName, gameId, page, entries.Count, nextCursor, revision);
    }

    private DocumentRead ReadDocument(
        string root,
        Guid gameId,
        bool stopAfterFirst,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref scanCount);
        var directory = Path.Combine(root, "achievements");
        if (!IsRealDirectory(root) || !IsRealDirectory(directory))
        {
            return DocumentRead.Empty();
        }

        var path = Path.Combine(directory, gameId.ToString("D") + ".json");
        if (!IsWithin(directory, path))
        {
            return DocumentRead.Empty();
        }

        BoundedFileRead read;
        try
        {
            read = reader.Read(path, (int)MaxDocumentBytes);
        }
        catch (Exception exception) when (IsIoFailure(exception))
        {
            // A link in the path or a race mid-read is an isolated empty result.
            return DocumentRead.Empty();
        }

        if (read.Status == BoundedFileReadStatus.TooLarge)
        {
            var tooLarge = $"Achievement data exceeds the {MaxDocumentBytes}-byte limit.";
            log?.Invoke($"Local achievement document rejected: {tooLarge}");
            return DocumentRead.Invalid(tooLarge);
        }

        if (read.Status != BoundedFileReadStatus.Ok || read.Bytes is not { Length: > 0 } bytes)
        {
            return DocumentRead.Empty();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (TryParse(bytes, directory, stopAfterFirst, cancellationToken,
                out var entries, out var providerName, out var error))
        {
            return DocumentRead.Ok(bytes, entries, providerName);
        }

        var rejected = error ?? "Achievement data is invalid.";
        log?.Invoke($"Local achievement document rejected: {rejected}");
        return DocumentRead.Invalid(rejected);
    }

    private bool TryParse(
        byte[] bytes,
        string directory,
        bool stopAfterFirst,
        CancellationToken cancellationToken,
        out List<AchievementEntry> entries,
        out string? providerName,
        out string? error)
    {
        entries = [];
        providerName = null;
        error = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes, JsonOptions);
        }
        catch (JsonException)
        {
            error = "Achievement data is not valid JSON.";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Achievement data must be a JSON object.";
                return false;
            }

            JsonElement? versionElement = null;
            JsonElement? providerElement = null;
            JsonElement? achievementsElement = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    error = $"Achievement data repeats the '{property.Name}' field.";
                    return false;
                }

                switch (property.Name)
                {
                    case "version":
                        versionElement = property.Value;
                        break;
                    case "provider":
                        providerElement = property.Value;
                        break;
                    case "achievements":
                        achievementsElement = property.Value;
                        break;
                    default:
                        error = $"Achievement data contains the unknown field '{property.Name}'.";
                        return false;
                }
            }

            if (versionElement is not { ValueKind: JsonValueKind.Number } version
                || !version.TryGetInt32(out var versionValue)
                || versionValue != 1)
            {
                error = "Achievement data must declare version 1.";
                return false;
            }

            if (providerElement is not { ValueKind: JsonValueKind.String } provider
                || !TryReadText(provider.GetString(), MaxProviderNameLength, allowLineBreaks: false,
                    out var documentProviderName))
            {
                error = "Achievement data must declare a bounded provider name.";
                return false;
            }

            providerName = documentProviderName;

            if (achievementsElement is not { ValueKind: JsonValueKind.Array } achievements)
            {
                error = "Achievement data must contain an achievements array.";
                return false;
            }

            if (achievements.GetArrayLength() > MaxAchievements)
            {
                error = $"Achievement data contains more than {MaxAchievements} records.";
                return false;
            }

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in achievements.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadRecord(element, directory, ids, out var entry))
                {
                    continue;
                }

                entries.Add(entry);
                if (stopAfterFirst)
                {
                    break;
                }
            }

            return true;
        }
    }

    private bool TryReadRecord(
        JsonElement element,
        string directory,
        HashSet<string> ids,
        out AchievementEntry entry)
    {
        entry = default;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string? id = null;
        string? name = null;
        string? description = null;
        string? icon = null;
        bool? unlocked = null;
        DateTimeOffset? unlockedAt = null;
        int? current = null;
        int? total = null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Add(property.Name))
            {
                return false;
            }

            switch (property.Name)
            {
                case "id":
                    if (!TryReadText(property.Value, MaxAchievementIdLength, allowLineBreaks: false, out var idText))
                    {
                        return false;
                    }

                    id = idText;
                    break;
                case "name":
                    if (!TryReadText(property.Value, MaxNameLength, allowLineBreaks: false, out var nameText))
                    {
                        return false;
                    }

                    name = nameText;
                    break;
                case "description":
                    if (!TryReadText(
                            property.Value,
                            MaxDescriptionLength,
                            allowLineBreaks: true,
                            out var descriptionText,
                            allowEmpty: true))
                    {
                        return false;
                    }

                    description = descriptionText;
                    break;
                case "icon":
                    if (!TryReadText(property.Value, MaxIconPathLength, allowLineBreaks: false, out var iconText))
                    {
                        return false;
                    }

                    icon = iconText;
                    break;
                case "unlocked":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return false;
                    }

                    unlocked = property.Value.GetBoolean();
                    break;
                case "unlockedAt":
                    if (property.Value.ValueKind != JsonValueKind.String
                        || property.Value.GetString() is not { } timestamp
                        || !TryReadTimestamp(timestamp, out var parsedAt))
                    {
                        return false;
                    }

                    unlockedAt = parsedAt;
                    break;
                case "progress":
                    if (!TryReadProgress(property.Value, out current, out total))
                    {
                        return false;
                    }

                    break;
                default:
                    return false;
            }
        }

        if (id is null
            || name is null
            || unlocked is not { } isUnlocked
            || ids.Contains(id)
            || (isUnlocked && unlockedAt is null)
            || (unlockedAt is { } stamp && stamp.Year < 1900))
        {
            return false;
        }

        if (icon is not null && !TryResolveIcon(directory, icon, out icon))
        {
            return false;
        }

        // Only a fully valid record claims its id, so an earlier malformed record cannot
        // shadow a later valid one with the same id.
        ids.Add(id);
        // The name length disambiguates the key even when names or ids contain ':'.
        var sortKey = isUnlocked
            ? string.Create(CultureInfo.InvariantCulture,
                $"u:{unlockedAt!.Value.UtcTicks:D19}:{id}")
            : current is { } currentValue && total is { } totalValue
                ? string.Create(CultureInfo.InvariantCulture,
                    $"l:{currentValue:D10}:{totalValue:D10}:{name.Length:D4}:{name}:{id}")
                : string.Create(CultureInfo.InvariantCulture, $"l:{name.Length:D4}:{name}:{id}");
        entry = new AchievementEntry(
            id,
            name,
            description,
            icon,
            isUnlocked,
            unlockedAt,
            current,
            total,
            sortKey);
        return true;
    }

    private static bool TryReadProgress(JsonElement element, out int? current, out int? total)
    {
        current = null;
        total = null;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Add(property.Name))
            {
                return false;
            }

            if (property.Name is not ("current" or "total")
                || property.Value.ValueKind != JsonValueKind.Number
                || !property.Value.TryGetInt32(out var value))
            {
                return false;
            }

            if (property.Name == "current")
            {
                current = value;
            }
            else
            {
                total = value;
            }
        }

        return current is >= 0
            && total is > 0 and <= MaxProgressTotal
            && current <= total;
    }

    private static bool TryReadText(
        JsonElement element,
        int maxLength,
        bool allowLineBreaks,
        out string text,
        bool allowEmpty = false)
    {
        text = string.Empty;
        if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } value)
        {
            return false;
        }

        return TryReadText(value, maxLength, allowLineBreaks, out text, allowEmpty);
    }

    private static bool TryReadText(
        string? value,
        int maxLength,
        bool allowLineBreaks,
        out string text,
        bool allowEmpty = false)
    {
        text = string.Empty;
        if (value is null || value.Length > maxLength)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (char.IsControl(character)
                && !(allowLineBreaks && character is '\r' or '\n' or '\t'))
            {
                return false;
            }
        }

        var trimmed = value.Trim();
        if (!allowEmpty && trimmed.Length == 0)
        {
            return false;
        }

        text = allowEmpty ? value : trimmed;
        return true;
    }

    private static bool TryReadTimestamp(string value, out DateTimeOffset timestamp) =>
        DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out timestamp);

    private bool TryResolveIcon(string directory, string icon, out string? resolved)
    {
        resolved = null;
        if (string.IsNullOrWhiteSpace(icon)
            || icon.Length > MaxIconPathLength
            || icon.StartsWith('/')
            || icon.Contains('\\')
            || icon.Any(char.IsControl))
        {
            return false;
        }

        var parts = icon.Split('/', StringSplitOptions.None);
        if (parts.Any(part => part.Length == 0 || part is "." or ".."))
        {
            return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(directory, icon));
        if (!IsWithin(directory, candidate))
        {
            return false;
        }

        var current = directory;
        foreach (var part in parts.AsSpan(0, parts.Length - 1))
        {
            current = Path.Combine(current, part);
            if (!IsRealDirectory(current))
            {
                return false;
            }
        }

        if (!AllowedExtensions.Contains(Path.GetExtension(candidate).ToLowerInvariant(), StringComparer.Ordinal)
            || !probe.IsRegularFile(candidate))
        {
            return false;
        }

        try
        {
            // OpenPackageFile re-verifies the leaf is a regular inode without following links.
            using var stream = probe.OpenPackageFile(candidate);
            var length = stream.Length;
            if (length <= 0 || length > MaxIconBytes)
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
            if (format is IconFormat.Unknown
                || !MatchesExtension(Path.GetExtension(candidate).ToLowerInvariant(), format))
            {
                return false;
            }

            if (format == IconFormat.Png && read < 24)
            {
                return false;
            }

            if (!LibraryArtworkLoader.ValidateImageDimensions(bytes))
            {
                return false;
            }

            resolved = candidate;
            return true;
        }
        catch (Exception exception) when (IsIoFailure(exception))
        {
            return false;
        }
    }

    private static int CompareEntries(AchievementEntry left, AchievementEntry right)
    {
        if (left.Unlocked != right.Unlocked)
        {
            return left.Unlocked ? -1 : 1;
        }

        if (left.Unlocked)
        {
            var byTime = right.UnlockedAt!.Value.UtcTicks.CompareTo(left.UnlockedAt!.Value.UtcTicks);
            if (byTime != 0)
            {
                return byTime;
            }
        }
        else
        {
            var leftHasProgress = left.CurrentProgress is not null && left.TotalProgress is not null;
            var rightHasProgress = right.CurrentProgress is not null && right.TotalProgress is not null;
            if (leftHasProgress && rightHasProgress)
            {
                var leftScaled = (long)left.CurrentProgress!.Value * right.TotalProgress!.Value;
                var rightScaled = (long)right.CurrentProgress!.Value * left.TotalProgress!.Value;
                if (leftScaled != rightScaled)
                {
                    return rightScaled.CompareTo(leftScaled);
                }
            }
            else if (leftHasProgress != rightHasProgress)
            {
                return leftHasProgress ? -1 : 1;
            }
        }

        var byName = string.Compare(left.Name, right.Name, StringComparison.Ordinal);
        return byName != 0
            ? byName
            : string.Compare(left.Id, right.Id, StringComparison.Ordinal);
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

    private static string BuildRevision(byte[] bytes)
    {
        var hash = 14695981039346656037UL;
        foreach (var value in bytes)
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }

        return string.Create(CultureInfo.InvariantCulture, $"v1:{bytes.Length}:{hash:x16}");
    }

    private static string EncodeCursor(string sortKey) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(sortKey));

    private static bool TryDecodeCursor(string cursor, out string sortKey)
    {
        sortKey = string.Empty;
        try
        {
            sortKey = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            return sortKey.Length is > 0 and <= MaxCursorLength / 2;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static IconFormat DetectFormat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return IconFormat.Png;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return IconFormat.Jpeg;
        }

        if (bytes.Length >= 12
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return IconFormat.WebP;
        }

        return IconFormat.Unknown;
    }

    private static bool MatchesExtension(string extension, IconFormat format) => format switch
    {
        IconFormat.Png => extension == ".png",
        IconFormat.Jpeg => extension is ".jpg" or ".jpeg",
        IconFormat.WebP => extension == ".webp",
        _ => false,
    };

    private static bool IsIoFailure(Exception exception) => exception is
        IOException or UnauthorizedAccessException or InvalidDataException
        or PlatformNotSupportedException or ArgumentException or NotSupportedException
        or System.Security.SecurityException;

    private enum DocumentStatus
    {
        Empty = 0,
        Invalid = 1,
        Ok = 2,
    }

    private enum IconFormat
    {
        Unknown = 0,
        Png = 1,
        Jpeg = 2,
        WebP = 3,
    }

    private sealed record DocumentRead(
        DocumentStatus Status,
        string? Error,
        List<AchievementEntry> Entries,
        byte[]? Bytes,
        string? ProviderName)
    {
        public static DocumentRead Empty() => new(DocumentStatus.Empty, null, [], null, null);

        public static DocumentRead Invalid(string error) => new(DocumentStatus.Invalid, error, [], null, null);

        public static DocumentRead Ok(byte[] bytes, List<AchievementEntry> entries, string? providerName) =>
            new(DocumentStatus.Ok, null, entries, bytes, providerName);
    }

    private readonly record struct AchievementEntry(
        string Id,
        string Name,
        string? Description,
        string? IconPath,
        bool Unlocked,
        DateTimeOffset? UnlockedAt,
        int? CurrentProgress,
        int? TotalProgress,
        string SortKey);
}
