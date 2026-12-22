using System.Globalization;
using System.Text;

namespace PingBoard.Core;

/// <summary>
/// The weekly message: how much of the week everything was up, what was down longest and what was
/// slowest. Built from records the board already keeps, and sent like an alert, so it is retried
/// and listed in the alert history like one.
/// </summary>
public static class WeeklySummary
{
    public const string EventName = "weekly_summary";

    private const int Hours = 7 * 24;
    private const int Listed = 5;

    /// <summary>One sent later than this describes the wrong week; the next is only days away.</summary>
    private static readonly TimeSpan CatchUp = TimeSpan.FromDays(3);

    /// <summary>The least time between two, short enough to move the day by one.</summary>
    private static readonly TimeSpan Apart = TimeSpan.FromHours(20);

    /// <summary>
    /// Whether a summary should go out now. The PC may have been off at the time chosen, so a missed
    /// one is still sent for three days.
    /// </summary>
    /// <param name="last">When the last one went, or <see cref="SwitchedOn"/>.</param>
    public static bool IsDue(DateTimeOffset last, DateTimeOffset now, DayOfWeek day, int hour)
    {
        // Wall clock throughout: eight in the morning stays eight when the clocks change.
        var local = now.DateTime;
        var slot = local.Date.AddDays(-(((int)local.DayOfWeek - (int)day + 7) % 7)).AddHours(hour);
        if (slot > local) slot = slot.AddDays(-7);

        // Measured to the slot and not to now: a time changed on the day itself makes a new slot a few
        // hours after the last summary, and waiting would only put off the repeat.
        return local - slot <= CatchUp && slot - last.DateTime >= Apart;
    }

    /// <summary>What to count from when it has just been switched on, so that a time still ahead today counts.</summary>
    public static DateTimeOffset SwitchedOn(DateTimeOffset now) => now - Apart;

    /// <param name="outagesPartial">The record of outages does not reach back a whole week.</param>
    public static AlertPayload Build(
        IReadOnlyList<(string Name, AvailabilityLog Log)> hosts,
        IReadOnlyList<Outage> outages,
        bool outagesPartial,
        DateTimeOffset now)
    {
        var from = now.AddHours(-Hours);
        var week = hosts
            .Select(h => (h.Name, Data: h.Log.Series(Hours, Hours, now)[0]))
            .Where(h => h.Data.HasData)
            .ToList();

        var down = outages
            .Where(o => o.Kind == TransitionKind.Hard && (o.End ?? now) > from && o.Start < now)
            .Select(o => (Outage: o, Within: (o.End ?? now) - (o.Start > from ? o.Start : from)))
            .OrderByDescending(o => o.Within)
            .ToList();
        var downtime = down.Aggregate(TimeSpan.Zero, (sum, o) => sum + o.Within);

        var number = $"{(outagesPartial ? "at least " : "")}{down.Count}";
        var count = down.Count == 0 ? "no outages" : $"{number} outage{(down.Count == 1 ? "" : "s")}";

        // The mean of the hosts, not of the probes: one checked every second would drown out sixty
        // checked every minute.
        var status = week.Count == 0
            ? "nothing was checked"
            : $"{Percent(week.Average(h => 100 - h.Data.LossPercent))} average uptime, {count}";

        var text = new StringBuilder();
        text.Append("The seven days to ").Append(Day(now)).Append('\n');

        if (week.Count > 0)
        {
            text.Append($"Average uptime: {Percent(week.Average(h => 100 - h.Data.LossPercent))} across {week.Count} host{(week.Count == 1 ? "" : "s")}\n");
            text.Append($"Outages: {(down.Count == 0 ? "none" : $"{number}, {TransitionJournal.Duration(downtime)} in total")}\n");

            var watched = Watched(hosts, now);
            if (watched < Hours - 8)
                text.Append($"Based on {watched} of {Hours} hours. The rest of the week nothing was checked: PingBoard was not running, or this PC was asleep.\n");

            Section("Lowest uptime", week.Where(h => h.Data.Ok < h.Data.Total)
                .OrderByDescending(h => h.Data.LossPercent)
                .Select(h => $"{Short(h.Name)}: {Percent(100 - h.Data.LossPercent)}"));
        }

        Section("Longest outages", down.Select(o =>
            $"{Short(o.Outage.TargetName)}: {TransitionJournal.Duration(o.Within)}, "
            + (o.Outage.Start < from ? "since before this week" : $"from {Time(o.Outage.Start)}")
            + (o.Outage.Ongoing ? ", still down" : $" to {Time(o.Outage.End!.Value)}")));

        // Under a millisecond nothing is slow, and naming it would suggest a problem.
        Section("Slowest hosts", week.Where(h => h.Data is { HasLatency: true, AvgMs: >= 1 })
            .OrderByDescending(h => h.Data.AvgMs)
            .Select(h => $"{Short(h.Name)}: {Ms(h.Data.AvgMs)} on average, 95% within {Ms(h.Data.P95Ms)}")
            .Take(3));

        return new AlertPayload("All hosts", "", EventName, status, now,
            Math.Round(downtime.TotalSeconds), 0, Environment.MachineName) { Text = text.ToString().TrimEnd('\n') };

        void Section(string title, IEnumerable<string> lines)
        {
            var list = lines.Take(Listed).ToList();
            if (list.Count == 0) return;
            text.Append('\n').Append(title).Append('\n');
            foreach (var line in list) text.Append("- ").Append(line).Append('\n');
        }
    }

    /// <summary>Hours of the week in which anything at all was checked.</summary>
    private static int Watched(IReadOnlyList<(string Name, AvailabilityLog Log)> hosts, DateTimeOffset now)
    {
        var any = new bool[Hours];
        foreach (var (_, log) in hosts)
        {
            var series = log.Series(Hours, 1, now);
            for (var i = 0; i < any.Length; i++) any[i] |= series[i].HasData;
        }

        return any.Count(x => x);
    }

    /// <summary>Chat services cut off a long message, so no name may be long enough to cause it.</summary>
    private static string Short(string name) => name.Length > 40 ? name[..39] + "…" : name;

    private static string Ms(double value) =>
        value.ToString("0", CultureInfo.InvariantCulture) + " ms";

    private static string Percent(double value) => AvailabilityLog.Format(value) + "%";
    private static string Day(DateTimeOffset t) => t.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture);
    private static string Time(DateTimeOffset t) => t.ToString("ddd HH:mm", CultureInfo.InvariantCulture);
}
