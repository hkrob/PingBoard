namespace PingBoard.Core;

/// <summary>
/// The kinds of event a notification can be raised for. Desktop notifications
/// (<see cref="Settings.DesktopEvents"/>) and webhook/email alerts (<see cref="AlertSettings.Events"/>)
/// each hold their own set, so someone can have certificate warnings emailed without a popup, or
/// the reverse.
/// </summary>
[Flags]
public enum NotifyEvents
{
    None = 0,

    /// <summary>The target stopped answering and was declared down.</summary>
    Down = 1,

    /// <summary>A down target answered again.</summary>
    Recovered = 2,

    /// <summary>The target crossed its latency or loss threshold while still replying.</summary>
    Degraded = 4,

    /// <summary>A degraded target came back within its thresholds.</summary>
    Normal = 8,

    /// <summary>A TLS certificate is close to expiry, or has expired.</summary>
    Certificate = 16,

    All = Down | Recovered | Degraded | Normal | Certificate,

    /// <summary>
    /// What a new board starts with, for both channels: outages, but not the soft events. Degraded
    /// is a condition to look at rather than an emergency, and certificate warnings were opt-in
    /// before they had their own switch.
    /// </summary>
    Default = Down | Recovered,
}

/// <summary>Maps transitions to <see cref="NotifyEvents"/>, and the set to and from its INI form.</summary>
public static class NotifyPolicy
{
    /// <summary>The single event a transition is, or <see cref="NotifyEvents.None"/> for one that is never announced.</summary>
    public static NotifyEvents EventOf(in StateTransition t)
    {
        // A degraded episode closed by an outage, or by its thresholds being removed: recorded for
        // the log, never announced (see StateTransition.IsSuperseded).
        if (t.IsSuperseded) return NotifyEvents.None;

        return t.Kind switch
        {
            TransitionKind.Certificate => NotifyEvents.Certificate,
            TransitionKind.Degraded => t.Up ? NotifyEvents.Normal : NotifyEvents.Degraded,
            _ => t.Up ? NotifyEvents.Recovered : NotifyEvents.Down,
        };
    }

    /// <summary>Whether <paramref name="enabled"/> asks for this transition to be announced.</summary>
    public static bool Allows(NotifyEvents enabled, in StateTransition t)
    {
        var e = EventOf(t);
        return e != NotifyEvents.None && (enabled & e) != 0;
    }

    /// <summary>INI form: the enabled names in a fixed order, comma separated; <c>None</c> when empty.</summary>
    public static string Format(NotifyEvents events)
    {
        events &= NotifyEvents.All;
        if (events == NotifyEvents.None) return "None";

        var names = new List<string>(5);
        foreach (var e in Singles)
            if ((events & e) != 0) names.Add(e.ToString());
        return string.Join(",", names);
    }

    /// <summary>
    /// Parses the INI form. Names are case-insensitive and unknown ones are ignored, so a file
    /// written by a later version that adds an event still loads here. Returns null when the value
    /// has no recognisable name at all (and is not <c>None</c>), so the caller can fall back.
    /// </summary>
    public static NotifyEvents? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var result = NotifyEvents.None;
        var recognised = false;
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("None", StringComparison.OrdinalIgnoreCase)) { recognised = true; continue; }
            foreach (var e in Singles)
            {
                if (part.Equals(e.ToString(), StringComparison.OrdinalIgnoreCase)) { result |= e; recognised = true; }
            }
        }
        return recognised ? result : null;
    }

    /// <summary>
    /// The desktop set for a board saved before 1.14, from its <c>NotifyOnChange</c> and
    /// <c>NotifyOnDegraded</c> keys. The old degraded switch also covered certificates and the
    /// "back to normal" message, and the old master switch silenced everything.
    /// </summary>
    public static NotifyEvents FromLegacyDesktop(bool notifyOnChange, bool notifyOnDegraded)
    {
        if (!notifyOnChange) return NotifyEvents.None;
        var e = NotifyEvents.Down | NotifyEvents.Recovered;
        if (notifyOnDegraded) e |= NotifyEvents.Degraded | NotifyEvents.Normal | NotifyEvents.Certificate;
        return e;
    }

    /// <summary>
    /// The webhook/email set for a board saved before 1.14, from <c>[Alerts]</c>
    /// <c>NotifyOnRecovery</c> and <c>NotifyOnDegraded</c>. The old recovery switch applied to
    /// every "it got better" message, the degraded one's included.
    /// </summary>
    public static NotifyEvents FromLegacyRemote(bool notifyOnRecovery, bool notifyOnDegraded)
    {
        var e = NotifyEvents.Down;
        if (notifyOnRecovery) e |= NotifyEvents.Recovered;
        if (notifyOnDegraded)
        {
            e |= NotifyEvents.Degraded | NotifyEvents.Certificate;
            if (notifyOnRecovery) e |= NotifyEvents.Normal;
        }
        return e;
    }

    private static readonly NotifyEvents[] Singles =
        [NotifyEvents.Down, NotifyEvents.Recovered, NotifyEvents.Degraded, NotifyEvents.Normal, NotifyEvents.Certificate];
}
