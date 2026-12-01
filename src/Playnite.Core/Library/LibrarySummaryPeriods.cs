namespace Playnite.Core.Library;

internal static class LibrarySummaryPeriods
{
    /// <summary>
    /// Resolves a local calendar period to its UTC half-open range. Local midnight is resolved
    /// explicitly: a skipped wall-clock time moves forward by the transition gap, and a repeated
    /// wall-clock time uses the earlier UTC instant. A session is then split by UTC overlap, which
    /// keeps 23- and 25-hour local days honest without reading ambient clock state.
    /// </summary>
    internal static (DateTime StartUtc, DateTime EndUtc) Range(
        LibrarySummaryPeriodKind kind, int year, int month, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        if (year is < 1 or > 9999)
        {
            throw new ArgumentOutOfRangeException(nameof(year));
        }

        if (month is < 1 or > 12)
        {
            throw new ArgumentOutOfRangeException(nameof(month));
        }

        // A year is always the calendar year, never a rolling 12 months anchored to the month
        // that happened to be selected before the grain changed.
        var startLocal = kind == LibrarySummaryPeriodKind.Month
            ? new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Unspecified)
            : new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var endLocal = kind == LibrarySummaryPeriodKind.Month
            ? startLocal.AddMonths(1)
            : startLocal.AddYears(1);
        return (ToUtc(startLocal, timeZone), ToUtc(endLocal, timeZone));
    }

    // TimeZoneInfo has no single "convert this possibly invalid/ambiguous wall clock" API that
    // reports its choice, so resolve both cases explicitly and deterministically.
    internal static DateTime ToUtc(DateTime local, TimeZoneInfo timeZone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (timeZone.IsInvalidTime(local))
        {
            var before = timeZone.GetUtcOffset(local.AddHours(-6));
            var after = timeZone.GetUtcOffset(local.AddHours(6));
            var gap = after - before;
            if (gap > TimeSpan.Zero)
            {
                local = local.Add(gap);
            }
        }

        if (timeZone.IsAmbiguousTime(local))
        {
            // UTC = local - offset, so the largest offset is the earlier instant.
            var offset = timeZone.GetAmbiguousTimeOffsets(local).Max();
            return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
        }

        return DateTime.SpecifyKind(local - timeZone.GetUtcOffset(local), DateTimeKind.Utc);
    }
}
