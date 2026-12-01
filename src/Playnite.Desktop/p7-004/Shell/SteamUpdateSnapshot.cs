using Playnite.Steam;
using Playnite.Steam.Sync;

namespace Playnite.Desktop.Shell;

/// <summary>What the local Steam manifest evidence can prove about an update, and nothing more.</summary>
internal enum SteamUpdateDisplayState
{
    Unknown = 0,
    UpdatePending = 1,
    UpToDate = 2,
}

internal static class SteamUpdateStatusText
{
    public const string Unknown = "Unknown";
    public const string UpdatePending = "Update pending";
    public const string UpToDate = "Up to date";

    public static string Label(SteamUpdateDisplayState state) => state switch
    {
        SteamUpdateDisplayState.UpdatePending => UpdatePending,
        SteamUpdateDisplayState.UpToDate => UpToDate,
        _ => Unknown,
    };
}

/// <summary>
/// One app's typed manifest evidence. The raw <see cref="SteamAppState"/> and
/// <see cref="StateFlags"/> stay available so the display projection never invents certainty:
/// only <see cref="SteamAppState.Installed"/> and <see cref="SteamAppState.UpdatePending"/>
/// produce an update claim, while broken, unavailable and unknown evidence stays unknown.
/// </summary>
internal sealed record SteamUpdateEvidence(
    uint AppId,
    SteamAppState ManifestState,
    uint StateFlags,
    DateTimeOffset? LastUpdated)
{
    internal SteamUpdateDisplayState DisplayState => ManifestState switch
    {
        SteamAppState.Installed => SteamUpdateDisplayState.UpToDate,
        SteamAppState.UpdatePending => SteamUpdateDisplayState.UpdatePending,
        _ => SteamUpdateDisplayState.Unknown,
    };
}

/// <summary>
/// An immutable snapshot of the update evidence observed by one Steam sync. It is session-only:
/// it is never persisted, so a restart reports unknown until the next sync.
/// </summary>
internal sealed class SteamUpdateSnapshot
{
    public static SteamUpdateSnapshot Empty { get; } = new(new Dictionary<uint, SteamUpdateEvidence>());

    private readonly IReadOnlyDictionary<uint, SteamUpdateEvidence> entries;

    private SteamUpdateSnapshot(IReadOnlyDictionary<uint, SteamUpdateEvidence> entries)
    {
        this.entries = entries;
    }

    public int Count => entries.Count;

    public static SteamUpdateSnapshot FromApps(IEnumerable<SteamApp> apps)
    {
        ArgumentNullException.ThrowIfNull(apps);
        var map = new Dictionary<uint, SteamUpdateEvidence>();
        foreach (var app in apps)
        {
            map[app.AppId] = new SteamUpdateEvidence(app.AppId, app.State, app.StateFlags, app.LastUpdated);
        }

        return new SteamUpdateSnapshot(map);
    }

    public SteamUpdateEvidence? Find(uint appId) =>
        entries.TryGetValue(appId, out var evidence) ? evidence : null;
}

/// <summary>
/// The session-scoped destination for sync evidence. A completed discovery replaces the whole
/// snapshot, so an app that disappeared from Steam stops claiming an old update state instead of
/// going stale. A failed or cancelled sync leaves the previous snapshot untouched.
/// </summary>
internal sealed class SteamUpdateSnapshotStore
{
    private readonly Lock gate = new();
    private SteamUpdateSnapshot current = SteamUpdateSnapshot.Empty;
    private long started;
    private long applied;

    public SteamUpdateSnapshot Current => Volatile.Read(ref current);

    /// <summary>
    /// Marks the start of a sync so a slow, superseded run cannot overwrite a later observation.
    /// </summary>
    public long BeginSync() => Interlocked.Increment(ref started);

    public void ApplyDiscovery(SteamSyncDiscovery discovery, long syncGeneration)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        lock (gate)
        {
            // Only the newest started sync may publish. A run that began earlier and finishes
            // later is stale evidence, even when nobody cancelled it.
            if (syncGeneration < applied)
            {
                return;
            }

            applied = syncGeneration;
            Volatile.Write(ref current, SteamUpdateSnapshot.FromApps(discovery.Apps));
        }
    }

    /// <summary>Copies evidence recorded by a sync the caller already ran on another runner.</summary>
    public void ApplySnapshot(SteamUpdateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (gate)
        {
            applied = Interlocked.Read(ref started);
            Volatile.Write(ref current, snapshot);
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            applied = Interlocked.Read(ref started);
            Volatile.Write(ref current, SteamUpdateSnapshot.Empty);
        }
    }
}

/// <summary>Lets the library view resolve the store owned by the active Steam sync provider.</summary>
internal interface ISteamUpdateSnapshotSource
{
    SteamUpdateSnapshotStore SteamUpdates { get; }
}
