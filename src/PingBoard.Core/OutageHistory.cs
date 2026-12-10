using System.Globalization;

namespace PingBoard.Core;

/// <summary>
/// Where one outage falls on a long-range latency graph, as fractions of the plotted width.
/// </summary>
/// <param name="From">Left edge, 0 at the start of the plotted period.</param>
/// <param name="To">Right edge, 1 at its end. Never less than <paramref name="From"/>.</param>
/// <param name="Degraded">A degraded period rather than an outage, so it can be shaded differently.</param>
/// <param name="Text">The same line the host's outage list shows, for a tooltip.</param>
public readonly record struct OutageBand(double From, double To, bool Degraded, string Text);

/// <summary>
/// One host's slice of the outage log, for its expanded row: the list under the graph and the
/// shading on it.
/// <para>
/// Read from <see cref="TransitionJournal.Outages"/>, so it holds what the outage log holds and
/// no more: the last <see cref="TransitionJournal.Capacity"/> transitions across the whole board.
/// A host on a quiet board keeps months; one beside a host that flaps keeps less.
/// </para>
/// </summary>
public static class OutageHistory
{
    /// <summary>How many of a host's outages its expanded row lists; the outage log has the rest.</summary>
    public const int ListLimit = 10;

    /// <summary>Most bands drawn on one graph. A 30-day view with more than this is a host to read in the log.</summary>
    public const int MaxBands = 24;

    /// <summary>
    /// The outages and degraded periods of <paramref name="target"/>, newest first, from a list
    /// already sorted newest first. Names match case-insensitively, like every other lookup.
    /// </summary>
    public static IReadOnlyList<Outage> ForTarget(IReadOnlyList<Outage> all, string target)
    {
        var mine = new List<Outage>();
        foreach (var o in all)
            if (string.Equals(o.TargetName, target, StringComparison.OrdinalIgnoreCase)) mine.Add(o);
        return mine;
    }

    /// <summary>
    /// One outage as a line: when it started and ended, how long, and what kind.
    /// <c>Tue 9 Dec 00:38:12 – 04:00:51 · 3h 22m · TIMEOUT</c>. The end carries its own date
    /// only when it fell on another day, and a running outage ends in "now".
    /// </summary>
    public static string Line(in Outage o, DateTimeOffset now, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var start = o.Start.ToLocalTime();

        string end;
        if (o.End is { } e)
        {
            var local = e.ToLocalTime();
            end = local.Date == start.Date
                ? local.ToString("HH:mm:ss", culture)
                : local.ToString("ddd d MMM HH:mm:ss", culture);
        }
        else end = "now";

        var duration = o.Ongoing
            ? TransitionJournal.Duration(now - o.Start) + " so far"
            : TransitionJournal.Duration(o.Duration);

        var what = o.Kind == TransitionKind.Degraded ? "DEGRADED"
            : o.Cause == TargetStatus.Unknown ? "down (cause not recorded)"
            : o.Cause.Label();

        return $"{start.ToString("ddd d MMM HH:mm:ss", culture)} – {end} · {duration} · {what}";
    }

    /// <summary>
    /// The heading over the list: how many there are, and whether all of them are shown.
    /// </summary>
    public static string Caption(int total) => total switch
    {
        0 => "Outage history · none recorded",
        <= ListLimit => $"Outage history · {total}",
        _ => $"Outage history · latest {ListLimit} of {total}",
    };

    /// <summary>
    /// The shading for a long-range graph covering the last <paramref name="hours"/> hours, which
    /// ends with the current hour (the window <see cref="AvailabilityLog.Series"/> plots). An
    /// outage overlapping the window is clipped to it; one wholly outside is left out. At most
    /// <paramref name="max"/> bands, the newest kept, from <paramref name="outages"/> sorted
    /// newest first.
    /// </summary>
    public static IReadOnlyList<OutageBand> Bands(
        IReadOnlyList<Outage> outages, int hours, DateTimeOffset now, int max = MaxBands,
        IFormatProvider? culture = null)
    {
        if (hours <= 0 || outages.Count == 0 || max <= 0) return [];

        // Local wall-clock hours, exactly as the hourly record keys them, so a band lands over the
        // bars of the hours it covers.
        var newest = AvailabilityLog.HourOf(now);
        var windowStart = AvailabilityLog.StartOf(newest - hours + 1);
        var span = (double)hours;

        double Position(DateTimeOffset when) =>
            Math.Clamp((when.LocalDateTime - windowStart).TotalHours / span, 0, 1);

        var bands = new List<OutageBand>(Math.Min(max, outages.Count));
        foreach (var o in outages)
        {
            var end = o.End ?? now;
            var from = Position(o.Start);
            var to = Position(end);

            // Wholly before the window (both clamp to 0), or after it (both clamp to 1, which only
            // a clock change can produce). A zero-length outage inside the window is kept: the
            // graph gives every band a minimum width.
            if (end.LocalDateTime < windowStart || from >= 1) continue;

            bands.Add(new OutageBand(from, Math.Max(from, to), o.Kind == TransitionKind.Degraded, Line(o, now, culture)));
            if (bands.Count == max) break;
        }
        return bands;
    }
}
