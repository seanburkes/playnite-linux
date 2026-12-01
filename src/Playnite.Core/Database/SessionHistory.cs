namespace Playnite.Core.Database;

/// <summary>Terminal state recorded for one confirmed, locally tracked game session.</summary>
public enum TrackedSessionTerminalState
{
    Completed,
    Stopped,
    Crashed,
    Degraded,
    Unknown,
}

/// <summary>
/// One immutable raw interval of locally tracked play. The identity is the idempotency key:
/// recording the same confirmed session twice must not create a second row or add its playtime
/// to the aggregate again.
/// </summary>
public sealed record TrackedSessionHistory(
    Guid SessionId,
    Guid GameId,
    DateTime StartedUtc,
    DateTime EndedUtc,
    ulong TrackedSeconds,
    TrackedSessionTerminalState TerminalState,
    string Source)
{
    /// <summary>Provenance for sessions tracked from the Linux process observer.</summary>
    public const string LocalProcessSource = "local-process";
}

/// <summary>Read and write access to the additive session-history table.</summary>
public sealed class SessionHistoryRepository
{
    private readonly LibrarySession session;

    internal SessionHistoryRepository(LibrarySession session) => this.session = session;

    /// <summary>
    /// Records one confirmed session and the matching aggregate playtime/playcount/last-activity
    /// update in the caller's transaction. Returns false when the session identity was already
    /// recorded or its game no longer exists; a duplicate never adds aggregate playtime.
    /// </summary>
    public async Task<bool> RecordAsync(TrackedSessionHistory entry, DateTime activityUtc)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.SessionId == Guid.Empty)
        {
            throw new ArgumentException("A tracked session needs a stable identity.", nameof(entry));
        }

        if (entry.GameId == Guid.Empty)
        {
            throw new ArgumentException("A tracked session needs a game identity.", nameof(entry));
        }

        if (entry.StartedUtc.Kind == DateTimeKind.Unspecified || entry.EndedUtc.Kind == DateTimeKind.Unspecified)
        {
            throw new ArgumentException("Tracked session timestamps must have an explicit kind.", nameof(entry));
        }

        if (entry.EndedUtc < entry.StartedUtc)
        {
            throw new ArgumentException("A tracked session cannot end before it starts.", nameof(entry));
        }

        if (string.IsNullOrWhiteSpace(entry.Source))
        {
            throw new ArgumentException("A tracked session needs a source.", nameof(entry));
        }

        var sessionId = entry.SessionId.ToString("D");
        var alreadyRecorded = await session.QuerySingleOrDefaultAsync<int>(
            "SELECT 1 FROM session_history WHERE Id=@Id;", new { Id = sessionId }).ConfigureAwait(false) == 1;
        if (alreadyRecorded)
        {
            return false;
        }

        var existing = await session.Games.GetAsync(entry.GameId).ConfigureAwait(false);
        if (existing is null)
        {
            return false;
        }

        var game = existing.Value;
        game.Playtime = ulong.MaxValue - game.Playtime < entry.TrackedSeconds
            ? ulong.MaxValue
            : game.Playtime + entry.TrackedSeconds;
        game.PlayCount = game.PlayCount == ulong.MaxValue
            ? ulong.MaxValue
            : game.PlayCount + 1;
        game.LastActivity = activityUtc;
        await session.Games.UpdateAsync(new StoredGame(game, existing.LegacyJson)).ConfigureAwait(false);

        await session.ExecuteAsync("""
            INSERT INTO session_history(Id, GameId, StartedUtc, EndedUtc, TrackedSeconds, TerminalState, Source, RecordedUtc)
            VALUES (@Id, @GameId, @StartedUtc, @EndedUtc, @TrackedSeconds, @TerminalState, @Source, @RecordedUtc);
            """, new
        {
            Id = sessionId,
            GameId = entry.GameId.ToString("D"),
            StartedUtc = StorageValues.Timestamp(entry.StartedUtc),
            EndedUtc = StorageValues.Timestamp(entry.EndedUtc),
            TrackedSeconds = StorageValues.Unsigned(entry.TrackedSeconds),
            TerminalState = TerminalStateValue(entry.TerminalState),
            entry.Source,
            RecordedUtc = StorageValues.Timestamp(activityUtc),
        }).ConfigureAwait(false);
        return true;
    }

    /// <summary>Returns the total number of recorded sessions. Bounded by the index.</summary>
    public Task<int> CountAsync() =>
        session.QuerySingleOrDefaultAsync<int>("SELECT COUNT(*) FROM session_history;");

    /// <summary>Reads recorded sessions in deterministic start order.</summary>
    public async Task<IReadOnlyList<TrackedSessionHistory>> GetAllAsync()
    {
        var rows = await session.QueryAsync<SessionRow>(
            "SELECT Id, GameId, StartedUtc, EndedUtc, TrackedSeconds, TerminalState, Source FROM session_history ORDER BY StartedUtc, Id;")
            .ConfigureAwait(false);
        return rows.Select(row => row.ToHistory()).ToArray();
    }

    private static string TerminalStateValue(TrackedSessionTerminalState state) => state switch
    {
        TrackedSessionTerminalState.Completed => "completed",
        TrackedSessionTerminalState.Stopped => "stopped",
        TrackedSessionTerminalState.Crashed => "crashed",
        TrackedSessionTerminalState.Degraded => "degraded",
        _ => "unknown",
    };

    private sealed class SessionRow
    {
        public string Id { get; set; } = "";
        public string GameId { get; set; } = "";
        public string StartedUtc { get; set; } = "";
        public string EndedUtc { get; set; } = "";
        public string TrackedSeconds { get; set; } = "00000000000000000000";
        public string TerminalState { get; set; } = "unknown";
        public string Source { get; set; } = "";

        public TrackedSessionHistory ToHistory() => new(
            Guid.Parse(Id),
            Guid.Parse(GameId),
            StorageValues.Timestamp(StartedUtc)!.Value,
            StorageValues.Timestamp(EndedUtc)!.Value,
            StorageValues.Unsigned(TrackedSeconds),
            TerminalState switch
            {
                "completed" => TrackedSessionTerminalState.Completed,
                "stopped" => TrackedSessionTerminalState.Stopped,
                "crashed" => TrackedSessionTerminalState.Crashed,
                "degraded" => TrackedSessionTerminalState.Degraded,
                _ => TrackedSessionTerminalState.Unknown,
            },
            Source);
    }
}
